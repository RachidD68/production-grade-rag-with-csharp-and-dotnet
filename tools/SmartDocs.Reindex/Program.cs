// tools/SmartDocs.Reindex — the Ch 25 generation runbook as a command line.
//
// A thin shell over SmartDocs.Operations.Generations: ReindexCli parses the command and
// prints the result, ReindexCommands runs it over IndexGenerationLifecycle (generation
// scope) and DocumentPublicationService (document scope). This file only composes.
//
//   dotnet run --project tools/SmartDocs.Reindex              # offline demo, exit 0
//   dotnet run --project tools/SmartDocs.Reindex -- status --state ./state
//   dotnet run --project tools/SmartDocs.Reindex -- discover --model bag-of-words-256 --dimensions 256 --state ./state --qdrant localhost:6334
//   dotnet run --project tools/SmartDocs.Reindex -- build g-20261119-001 --source ./data/hr-policies --state ./state --qdrant localhost:6334
//
// Durable state (--state, default ./.smartdocs-reindex): the generation registry
// ({state}/generations), the document registry ({state}/registry) and the erasure log
// ({state}/erasures) are file journals with a single-writer lock, so
// this tool is THE writer and the API and MCP hosts read beside it. With --qdrant, each
// generation is a Qdrant collection "{alias}__{id}" and the active pointer is the Qdrant
// alias (new Qdrant generations are hybrid: named dense + sparse vectors, the layout the
// Qdrant hybrid retriever queries; --qdrant-layout dense keeps one vector); with
// --azure-search, an Azure AI Search index "{alias}-{id}" and the search alias; with
// --postgres (a connection string, or env:VARIABLE), a pgvector table "{alias}__{id}" and
// the pointer row "{alias}" of smartdocs_active_generation;
// --pointer file (or no backend) moves the file pointer in {state}/generations instead.
// Without a backend only discover, retire and status run (an in-memory index would not
// outlive the process). A build chunks with the chunker the generation spec names, stamps
// the parsers it lists, and embeds with --embedder (default offline: bag-of-words-256/256;
// or ollama, openai, azure-openai with the spec's model). See ReindexHostOptions.Usage.

using System.ClientModel;
using Azure;
using Azure.Identity;
using Azure.Search.Documents.Indexes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Qdrant.Client;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Evaluation;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Persistence;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Operations;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

if (!ReindexHostOptions.TrySplit(args, out var cli, out var host, out var hostError))
{
    await Console.Error.WriteLineAsync("error: " + hostError);
    await Console.Error.WriteLineAsync(ReindexCli.Usage + Environment.NewLine + ReindexHostOptions.Usage);
    return 2;
}
if (cli.Count == 0 || cli[0] == "demo")
{
    return await DemoAsync();
}

ReindexState opened;
try
{
    opened = await ReindexState.OpenAsync(host.State ?? ".smartdocs-reindex", host.Alias);
}
catch (InvalidOperationException ex)
{
    await Console.Error.WriteLineAsync("error: " + ex.Message);
    return 1;
}
await using var state = opened;

// The index backend and the pointer: Qdrant or Azure AI Search with their alias, or the
// file pointer in {state}/generations (the API's "file" pointer reads that folder).
// Azure AI Search signs in with AZURE_SEARCH_API_KEY, or with Entra ID without it.
const string AzureSearchKeyVariable = "AZURE_SEARCH_API_KEY";
using var backend = ReindexBackend.Select(host, state.Layout, new ReindexClients(
    (qdrantHost, port) => new QdrantClient(qdrantHost, port),
    endpoint => Environment.GetEnvironmentVariable(AzureSearchKeyVariable) is { Length: > 0 } key
        ? new SearchIndexClient(endpoint, new AzureKeyCredential(key))
        : new SearchIndexClient(endpoint, new DefaultAzureCredential())));
try
{
    await backend.PrepareAsync();   // the PostgreSQL pointer table, when --postgres is the backend
}
catch (NpgsqlException ex)
{
    await Console.Error.WriteLineAsync("error: PostgreSQL: " + ex.Message.Split('\n')[0].Trim());
    return 1;
}

var needsIndex = cli[0] is "build" or "validate" or "publish" or "rollback" or "collect";
if (needsIndex && !backend.HasIndex)
{
    await Console.Error.WriteLineAsync(
        $"error: '{cli[0]}' needs a vector backend: pass --qdrant host:port, --azure-search https://<service>.search.windows.net or --postgres <connection>. An in-memory index would not outlive this process; run without arguments for the offline demo.");
    return 1;
}

var lifecycle = new IndexGenerationLifecycle(state.Generations, backend.ActivePointer, backend.Provisioner, state.Erasures, state.Documents);
// The embedder of a build: offline by default, or Ollama / OpenAI / Azure OpenAI
// (keys from the environment; Azure OpenAI without a key signs in with Entra ID).
AuthenticationTokenProvider? azureCredential =
    host.Embedder == ReindexEmbedders.AzureOpenAI && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ReindexEmbedders.AzureOpenAIKeyVariable))
        ? new DefaultAzureCredential()
        : null;
// --invalidation-postgres: every document publish of a build and every generation move is
// broadcast on the PostgreSQL channel the API instances listen on (SmartDocs:Cache:Invalidation).
await using var invalidationSource = host.InvalidationPostgres is { } invalidation
    ? NpgsqlDataSource.Create(ReindexBackend.ResolveConnectionString(invalidation))
    : null;
var invalidations = invalidationSource is null
    ? null
    : new SmartDocs.Performance.Caching.CacheInvalidationPublisher(new SmartDocs.Performance.Caching.PostgresCacheInvalidationBus(invalidationSource));
var commands = new ReindexCommands(lifecycle, state.Generations, backend.ActivePointer, backend.Provisioner, state.Documents,
    ReindexEmbedders.For(host, Environment.GetEnvironmentVariable, azureCredential),
    new ReindexOptions
    {
        FilePointerDirectory = state.Layout.Generations,   // publish prints the pointer it moved
        Observers = invalidations is null ? [] : [invalidations],
        GenerationActivated = invalidations is null ? null : (active, ct) => invalidations.OnGenerationActivatedAsync(active.Id, ct),
    });
// The build reads --source with the chunker the generation's spec names and the parsers it lists.
try
{
    return await ReindexCli.RunAsync(
        cli, commands, Console.Out, Console.Error,
        source => (chunker, parsers) => ReindexSources.FromDirectory(source, host.Tenant, chunker, parsers),
        backend.IndexFormat);
}
catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException)
{
    // The search service refused the call, or no Entra ID credential could sign in.
    await Console.Error.WriteLineAsync("error: Azure AI Search: " + ex.Message.Split('\n')[0].Trim());
    return 1;
}
catch (NpgsqlException ex)
{
    await Console.Error.WriteLineAsync("error: PostgreSQL: " + ex.Message.Split('\n')[0].Trim());
    return 1;
}

// --- The offline demo: every verb, in one process, over in-memory parts. -----------

static async Task<int> DemoAsync()
{
    Console.WriteLine("=== SmartDocs reindex: index generations, offline demo ===");
    var generations = new InMemoryIndexGenerationRegistry("smartdocs");
    var pointer = new InMemoryActiveGenerationPointer();
    var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
    var erasures = new InMemoryErasureTombstoneLog();
    var documents = new InMemoryDocumentRegistry();
    var gate = new RetrievalEvaluationGate(
        DemoCorpus.GoldSet, _ => OfflineEmbedder(), documents,
        new RetrievalGateOptions { K = 3, MinRecallAtK = 0.8 },
        RetrievalEvaluationGate.RecordedMetricsOfActive(pointer, generations));
    var lifecycle = new IndexGenerationLifecycle(
        generations, pointer, provisioner, erasures, documents, [gate],
        new GenerationLifecycleOptions { RetentionPeriod = TimeSpan.Zero });   // demo only: collect at once
    var commands = new ReindexCommands(lifecycle, generations, pointer, provisioner, documents, _ => OfflineEmbedder());

    async Task<int> Run(params string[] command)
    {
        Console.WriteLine();
        Console.WriteLine("$ smartdocs-reindex " + string.Join(' ', command));
        return await ReindexCli.RunAsync(command, commands, Console.Out, Console.Error,
            name => (chunker, parsers) => DemoCorpus.Source(name, chunker, parsers[0]));
    }

    async Task<string> NewestAsync() => (await commands.StatusAsync()).Generations[^1].Id;

    var failures = 0;
    failures += await Run("discover", "--model", HashingEmbeddingGenerator.ModelId, "--dimensions", "256", "--reason", "first build");
    var g1 = await NewestAsync();
    failures += await Run("build", g1, "--source", "corpus-v1");
    failures += await Run("validate", g1);
    failures += await Run("publish", g1);

    failures += await Run("discover", "--model", HashingEmbeddingGenerator.ModelId, "--dimensions", "256", "--chunker", "recursive-400", "--reason", "re-chunk at 400");
    var g2 = await NewestAsync();
    failures += await Run("build", g2, "--source", "corpus-v2");
    failures += await Run("validate", g2);
    failures += await Run("publish", g2);

    // A GDPR erasure lands while g1 is retired: rolling back must not bring the text back.
    Console.WriteLine();
    Console.WriteLine("[erasure] tenant 'default', document 'doc-04' erased (receipt rcpt-0001).");
    await erasures.AppendAsync(new ErasureTombstone(0, "rcpt-0001", "default", "doc-04", [], DateTimeOffset.UtcNow));
    failures += await Run("rollback");
    failures += await Run("collect", g2);
    failures += await Run("status");

    Console.WriteLine();
    Console.WriteLine(failures == 0 ? "=== runbook complete: exit 0 ===" : "=== a step was refused: exit 1 ===");
    return failures == 0 ? 0 : 1;
}

static IEmbeddingService OfflineEmbedder() =>
    new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
        HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);

/// <summary>The demo corpus (two versions) and its gold set.</summary>
internal static class DemoCorpus
{
    private static readonly string[] Texts =
    [
        "Employees accrue twenty paid vacation days per fiscal year.",
        "Sick leave is unlimited for staff in good standing.",
        "Remote work is allowed up to three days per week with approval.",
        "Performance reviews occur annually each March.",
        "Parental leave provides eighteen weeks of fully paid time off.",
        "Expense reports must be filed within thirty days of travel.",
    ];

    public static readonly IReadOnlyList<GoldenItem> GoldSet =
    [
        Gold("How many paid vacation days do employees accrue?", "doc-00"),
        Gold("What is the remote work policy?", "doc-02"),
        Gold("When do performance reviews happen?", "doc-03"),
        Gold("When must expense reports be filed?", "doc-05"),
        Gold("Is sick leave unlimited?", "doc-01"),
    ];

    public static async IAsyncEnumerable<BackfillDocument> Source(string name, IChunker chunker, ParserIdentity parser)
    {
        for (var i = 0; i < Texts.Length; i++)
        {
            var text = name == "corpus-v2" && i == 2
                ? "Remote work is allowed up to four days per week with manager approval."
                : Texts[i];
            yield return await DocumentAsync($"doc-{i:00}", text, sequence: name == "corpus-v2" ? 2 : 1, chunker, parser);
        }
    }

    private static GoldenItem Gold(string query, string documentId) =>
        new(query, new HashSet<string>(StringComparer.Ordinal) { documentId });

    private static async Task<BackfillDocument> DocumentAsync(string id, string text, long sequence, IChunker chunker, ParserIdentity parser)
    {
        var sha = ContentHash.Sha256Hex(text);
        var revision = new DocumentRevision(
            "default", id, sequence, RevisionFingerprint.VersionOf(sha, parser, "default", null, "Internal"),
            sha, $"demo:///{id}", parser, null, "Internal", DateTimeOffset.UtcNow);
        var metadata = new DocumentMetadata(id, "hr-policies", "HR", "Global", "Internal", "Policy",
            2026, "Author", new DateOnly(2026, 1, 1), "HR Policy " + id);
        List<DocumentChunk> chunks = [];
        await foreach (var chunk in chunker.ChunkAsync(new Document(metadata, text, $"demo:///{id}")))
        {
            chunks.Add(chunk);
        }
        return new BackfillDocument(revision, chunks);
    }
}
