using Npgsql;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Hybrid;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// One pgvector table per index generation, named by
/// <see cref="IndexGeneration.PhysicalIndexName"/> (<c>{alias}__{id}</c>): the table
/// <see cref="PostgresHybridRetriever"/> reads once a request is pinned to it, beside the
/// <see cref="PostgresGenerationPointer"/> row that names the active one.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CreateAsync"/> refuses a table that already exists, then creates the table
/// and its HNSW, GIN, chunk-id and tenant indexes (<see cref="PostgresVectorStore"/>),
/// with the dimensions and distance of the generation's <see cref="EmbeddingProfile"/>.
/// <see cref="Open"/> never touches the database. <see cref="DropAsync"/> refuses a table
/// that a row of the pointer table still names, and returns quietly when the table is
/// already gone, as the Qdrant and Azure AI Search provisioners do.
/// </para>
/// <para>
/// The provisioner and the pointer must share the database and the pointer table name,
/// so the drop check sees the row a publish moved.
/// </para>
/// </remarks>
public sealed class PostgresGenerationIndexProvisioner : IGenerationIndexProvisioner
{
    /// <summary>The <see cref="IndexGenerationSpec.IndexFormatVersion"/> of a pgvector generation.</summary>
    public const string IndexFormat = "pgvector/hnsw/v1";

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _pointerTable;

    /// <param name="dataSource">The Npgsql data source (caller-owned).</param>
    /// <param name="pointerTableName">The pointer table the drop check reads. Default <see cref="PostgresGenerationPointer.DefaultTableName"/>.</param>
    public PostgresGenerationIndexProvisioner(
        NpgsqlDataSource dataSource,
        string pointerTableName = PostgresGenerationPointer.DefaultTableName)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        PostgresHybridRetriever.ThrowIfIdentifierTooLong(pointerTableName);
        _dataSource = dataSource;
        _pointerTable = pointerTableName;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The generation's table already exists.</exception>
    public async Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        var store = (PostgresVectorStore)Open(generation);
        if (await TableExistsAsync(store.CollectionName, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Physical index '{store.CollectionName}' of generation '{generation.Id}' already exists.");
        }
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        return store;
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The physical index name is over 63 bytes, or the distance is unknown.</exception>
    public IVectorStore Open(IndexGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var embedding = generation.Spec.Embedding;
        return new PostgresVectorStore(_dataSource, generation.PhysicalIndexName, embedding.Dimensions, embedding.Distance);
    }

    /// <inheritdoc />
    public async ValueTask<bool?> ExistsAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        return await TableExistsAsync(generation.PhysicalIndexName, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">A pointer row still names the generation's table.</exception>
    public async Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var table = generation.PhysicalIndexName;
        if (!await TableExistsAsync(table, cancellationToken).ConfigureAwait(false))
        {
            return;
        }
        if (await TableExistsAsync(_pointerTable, cancellationToken).ConfigureAwait(false))
        {
            await using var check = _dataSource.CreateCommand(PointerCheckSql(_pointerTable));
            check.Parameters.AddWithValue("physical_index", table);
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string pointer)
            {
                throw new InvalidOperationException(
                    $"Physical index '{table}' is still named by pointer '{pointer}'; move the pointer before dropping it.");
            }
        }
        await using var drop = _dataSource.CreateCommand(DropSql(table));
        await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TableExistsAsync(string table, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand(ExistsSql);
        command.Parameters.AddWithValue("name", PostgresHybridRetriever.Quote(table));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    /// <summary>Whether a relation exists on the search path; <c>@name</c> is the quoted identifier.</summary>
    internal const string ExistsSql = "SELECT to_regclass(@name) IS NOT NULL";

    /// <summary>The name of a pointer row that names <c>@physical_index</c>, if any.</summary>
    internal static string PointerCheckSql(string pointerTable) =>
        $"SELECT {PostgresHybridRetriever.Quote("name")} FROM {PostgresHybridRetriever.Quote(pointerTable)} "
        + $"WHERE {PostgresHybridRetriever.Quote("physical_index")} = @physical_index LIMIT 1";

    /// <summary>Drops a generation table (its indexes go with it).</summary>
    internal static string DropSql(string table) => $"DROP TABLE IF EXISTS {PostgresHybridRetriever.Quote(table)}";
}
