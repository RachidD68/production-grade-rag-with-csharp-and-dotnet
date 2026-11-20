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
// alias; without it only discover, retire and status run (an in-memory index would not
// outlive the process). The embedder is the offline bag-of-words model. A build chunks
// with the chunker the generation spec names and stamps the parsers it lists.

using Microsoft.Extensions.Logging.Abstractions;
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

var (cli, host) = SplitHostOptions(args);
if (cli.Count == 0 || cli[0] == "demo")
{
    return await DemoAsync();
}

var needsIndex = cli[0] is "build" or "validate" or "publish" or "rollback" or "collect";
if (needsIndex && host.Qdrant is null)
{
    await Console.Error.WriteLineAsync(
        $"error: '{cli[0]}' needs a vector backend: pass --qdrant host:port. An in-memory index would not outlive this process; run without arguments for the offline demo.");
    return 1;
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
var (generations, documents, erasures) = (state.Generations, state.Documents, state.Erasures);

IActiveGenerationPointer pointer;
IGenerationIndexProvisioner provisioner;
string indexFormat;
QdrantClient? qdrant = null;
if (host.Qdrant is { } endpoint)
{
    var parts = endpoint.Split(':', 2);
    qdrant = new QdrantClient(parts[0], parts.Length == 2 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 6334);
    pointer = new QdrantAliasGenerationPointer(qdrant, host.Alias);
    provisioner = new QdrantGenerationIndexProvisioner(qdrant);
    indexFormat = "qdrant/hnsw/v1";
}
else
{
    pointer = new FileActiveGenerationPointer(Path.Combine(state.Layout.Root, "pointer"));
    provisioner = new NoIndexProvisioner();
    indexFormat = "none";
}

using (qdrant)
{
    var lifecycle = new IndexGenerationLifecycle(generations, pointer, provisioner, erasures, documents);
    var commands = new ReindexCommands(lifecycle, generations, pointer, provisioner, documents, _ => OfflineEmbedder());
    // The build reads --source with the chunker the generation's spec names and the parsers it lists.
    return await ReindexCli.RunAsync(
        cli, commands, Console.Out, Console.Error,
        source => (chunker, parsers) => ReindexSources.FromDirectory(source, host.Tenant, chunker, parsers),
        indexFormat);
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

static (List<string> Cli, HostOptions Host) SplitHostOptions(string[] args)
{
    var cli = new List<string>();
    var host = new HostOptions();
    for (var i = 0; i < args.Length; i++)
    {
        var value = i + 1 < args.Length ? args[i + 1] : null;
        switch (args[i])
        {
            case "--state" when value is not null: host = host with { State = value }; i++; break;
            case "--qdrant" when value is not null: host = host with { Qdrant = value }; i++; break;
            case "--alias" when value is not null: host = host with { Alias = value }; i++; break;
            case "--tenant" when value is not null: host = host with { Tenant = value }; i++; break;
            default: cli.Add(args[i]); break;
        }
    }
    return (cli, host);
}

/// <summary>Where the tool keeps its state and which backend it writes.</summary>
internal sealed record HostOptions(string? State = null, string? Qdrant = null, string Alias = "smartdocs", string Tenant = "default");

/// <summary>Refuses every index operation: without --qdrant there is no index that outlives the process.</summary>
internal sealed class NoIndexProvisioner : IGenerationIndexProvisioner
{
    private const string Message = "No vector backend is configured: pass --qdrant host:port.";

    public Task<IVectorStore> CreateAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Message);

    public IVectorStore Open(IndexGeneration generation) => throw new InvalidOperationException(Message);

    public Task DropAsync(IndexGeneration generation, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Message);
}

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
