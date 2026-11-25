using System.Globalization;
using Azure.Search.Documents.Indexes;
using Npgsql;
using Qdrant.Client;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.Operations.Generations;

/// <summary>Builds the service clients of a <see cref="ReindexBackend"/>; the tool passes real ones, tests fakes.</summary>
/// <param name="Qdrant">A Qdrant client for a gRPC host and port.</param>
/// <param name="AzureSearch">A search-service index client for an endpoint (the tool signs in with a key or Entra ID).</param>
/// <param name="Postgres">A data source for a connection string; <see langword="null"/> uses <see cref="NpgsqlDataSource.Create(string)"/>.</param>
public sealed record ReindexClients(
    Func<string, int, QdrantClient> Qdrant,
    Func<Uri, SearchIndexClient> AzureSearch,
    Func<string, NpgsqlDataSource>? Postgres = null);

/// <summary>
/// The index backend and active pointer the reindex tool writes, selected from the host
/// options so that they are the ones the API composition reads:
/// <list type="table">
///   <item><term><c>--qdrant host:port</c></term><description><see cref="QdrantGenerationIndexProvisioner"/> (a collection <c>{alias}__{id}</c> per generation) and the <see cref="QdrantAliasGenerationPointer"/> (API pointer <c>qdrant-alias</c>). New generations are discovered in <see cref="QdrantGenerationIndexProvisioner.HybridIndexFormat"/>: a named dense vector plus the IDF-modified sparse vector the Qdrant hybrid retriever queries (<c>--qdrant-layout dense</c> keeps one unnamed vector).</description></item>
///   <item><term><c>--postgres &lt;connection&gt;</c></term><description><see cref="PostgresGenerationIndexProvisioner"/> (a pgvector table <c>{alias}__{id}</c> per generation, HNSW-indexed) and the <see cref="PostgresGenerationPointer"/> row named after the alias (API pointer <c>postgres-row</c>). <c>env:VARIABLE</c> reads the connection string from the environment.</description></item>
///   <item><term><c>--azure-search https://...</c></term><description><see cref="AzureSearchGenerationIndexProvisioner"/> (an index <c>{alias}-{id}</c> per generation) and the <see cref="AzureSearchAliasGenerationPointer"/> (API pointer <c>azure-search-alias</c>, the AzureReference default).</description></item>
///   <item><term>neither</term><description>No index (the index commands are refused), and the <see cref="FileActiveGenerationPointer"/> in <c>{state}/generations</c>, the folder the API's <c>file</c> pointer reads (<c>SmartDocs:Generations:Directory</c>).</description></item>
/// </list>
/// <c>--pointer file</c> keeps the file pointer beside a Qdrant or Azure AI Search index:
/// that is the LocalReference composition, whose default pointer is <c>file</c>.
/// </summary>
public sealed class ReindexBackend : IDisposable
{
    private readonly IDisposable? _client;

    private ReindexBackend(
        IActiveGenerationPointer pointer, IGenerationIndexProvisioner provisioner, string indexFormat, bool hasIndex, IDisposable? client)
    {
        ActivePointer = pointer;
        Provisioner = provisioner;
        IndexFormat = indexFormat;
        HasIndex = hasIndex;
        _client = client;
    }

    /// <summary>The active pointer that <c>publish</c> and <c>rollback</c> move.</summary>
    public IActiveGenerationPointer ActivePointer { get; }

    /// <summary>Creates, opens and drops each generation's physical index.</summary>
    public IGenerationIndexProvisioner Provisioner { get; }

    /// <summary>The default <c>--format</c> of <c>discover</c> on this backend.</summary>
    public string IndexFormat { get; }

    /// <summary>Whether an index outlives the process; without one, only discover, retire and status run.</summary>
    public bool HasIndex { get; }

    /// <summary>Select the backend and pointer of <paramref name="host"/>.</summary>
    /// <param name="host">The host options (validated by <see cref="ReindexHostOptions.TrySplit"/>).</param>
    /// <param name="layout">The state layout; the file pointer lives in <see cref="ReindexStateLayout.Generations"/>.</param>
    /// <param name="clients">Builds the service clients.</param>
    public static ReindexBackend Select(ReindexHostOptions host, ReindexStateLayout layout, ReindexClients clients)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(clients);
        var filePointer = host.PointerKind == ReindexHostOptions.FilePointer
            || (host.Qdrant is null && host.AzureSearch is null && host.Postgres is null);
        IActiveGenerationPointer FilePointer() => new FileActiveGenerationPointer(layout.Generations);

        if (host.Qdrant is { } endpoint)
        {
            var parts = endpoint.Split(':', 2);
            var port = parts.Length == 2 ? int.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture) : 6334;
            var qdrant = clients.Qdrant(parts[0], port);
            // The provisioner follows each generation's recorded format, so an older
            // single-vector generation still opens as one; new ones are hybrid by default.
            var format = host.QdrantLayout == ReindexHostOptions.DenseLayout
                ? QdrantGenerationIndexProvisioner.DenseIndexFormat
                : QdrantGenerationIndexProvisioner.HybridIndexFormat;
            return new ReindexBackend(
                filePointer ? FilePointer() : new QdrantAliasGenerationPointer(qdrant, host.Alias),
                new QdrantGenerationIndexProvisioner(qdrant), format, hasIndex: true, qdrant);
        }
        if (host.Postgres is { } postgres)
        {
            var connectionString = ResolveConnectionString(postgres);
            var dataSource = clients.Postgres?.Invoke(connectionString) ?? NpgsqlDataSource.Create(connectionString);
            return new ReindexBackend(
                filePointer ? FilePointer() : new PostgresGenerationPointer(dataSource, host.Alias),
                new PostgresGenerationIndexProvisioner(dataSource), PostgresGenerationIndexProvisioner.IndexFormat, hasIndex: true, dataSource);
        }
        if (host.AzureSearch is { } search)
        {
            var index = clients.AzureSearch(new Uri(search));
            return new ReindexBackend(
                filePointer ? FilePointer() : new AzureSearchAliasGenerationPointer(index, host.Alias),
                new AzureSearchGenerationIndexProvisioner(index), "azure-search/hnsw/v1", hasIndex: true, client: null);
        }
        return new ReindexBackend(FilePointer(), new NoIndexProvisioner(), "none", hasIndex: false, client: null);
    }

    /// <summary>
    /// Create what the pointer needs before its first read: the pointer table of a
    /// <see cref="PostgresGenerationPointer"/> (idempotent). Nothing for the other pointers.
    /// </summary>
    public async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        if (ActivePointer is PostgresGenerationPointer row)
        {
            await row.EnsureTableExistsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The connection string of <c>--postgres</c>: the value itself, or the environment
    /// variable it names with <c>env:VARIABLE</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The named variable is not set.</exception>
    public static string ResolveConnectionString(string value, Func<string, string?>? environment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!value.StartsWith("env:", StringComparison.Ordinal))
        {
            return value;
        }
        var name = value["env:".Length..];
        return (environment ?? Environment.GetEnvironmentVariable)(name) is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : throw new InvalidOperationException($"--postgres env:{name}: the environment variable {name} is not set.");
    }

    /// <inheritdoc />
    public void Dispose() => _client?.Dispose();

    /// <summary>Refuses every index operation: without a backend there is no index that outlives the process.</summary>
    private sealed class NoIndexProvisioner : IGenerationIndexProvisioner
    {
        private const string Message = "No vector backend is configured: pass --qdrant host:port, --azure-search https://<service>.search.windows.net or --postgres <connection>.";

        public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Message);

        public IVectorStore Open(IndexGeneration generation) => throw new InvalidOperationException(Message);

        public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Message);
    }
}
