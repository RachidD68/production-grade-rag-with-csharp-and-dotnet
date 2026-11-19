using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Registry;
using SmartDocs.Evaluation;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Operations;

/// <summary>An offline corpus, gold set and embedder shared by the reindex tests.</summary>
internal static class ReindexFixtures
{
    public static readonly DateTimeOffset Start = new(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);

    public static readonly ParserIdentity Parser = new("markdown-frontmatter", "2.0.0");

    public static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile(HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions, "cosine"),
        "recursive-800",
        [Parser],
        "in-memory/brute-force/v1",
        "first build");

    public static readonly (string Id, string Text)[] Corpus =
    [
        ("doc-00", "Employees accrue twenty paid vacation days per fiscal year."),
        ("doc-01", "Remote work is allowed up to three days per week with approval."),
        ("doc-02", "Parental leave provides eighteen weeks of fully paid time off."),
        ("doc-03", "Stock options vest over four years with a one-year cliff."),
    ];

    public static readonly IReadOnlyList<GoldenItem> GoldSet =
    [
        new("How many paid vacation days do employees accrue?", new HashSet<string>(StringComparer.Ordinal) { "doc-00" }),
        new("Is remote work allowed three days per week?", new HashSet<string>(StringComparer.Ordinal) { "doc-01" }),
        new("How many weeks of parental leave are paid?", new HashSet<string>(StringComparer.Ordinal) { "doc-02" }),
        new("How do stock options vest?", new HashSet<string>(StringComparer.Ordinal) { "doc-03" }),
    ];

    public static IEmbeddingService Embedder() =>
        new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
            HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);

    public static BackfillDocument Document(string tenant, string id, string text, long sequence = 1)
    {
        var sha = ContentHash.Sha256Hex(text);
        var revision = new DocumentRevision(
            tenant, id, sequence, RevisionFingerprint.VersionOf(sha, Parser, tenant, null, "Internal"),
            sha, $"file:///{id}.md", Parser, null, "Internal", Start);
        var meta = new DocumentMetadata(id, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author", new DateOnly(2026, 1, 1), "Title " + id);
        return new BackfillDocument(revision, [new DocumentChunk(id + "#0", id, 0, text, 0, text.Length, meta)]);
    }

    public static async IAsyncEnumerable<BackfillDocument> Source(params (string Id, string Text)[] documents)
    {
        foreach (var (id, text) in documents)
        {
            await Task.Yield();
            yield return Document("default", id, text);
        }
    }
}

/// <summary>ReindexCommands over in-memory parts and a mutable clock.</summary>
internal sealed class ReindexHarness
{
    public ReindexHarness(IEnumerable<IGenerationGate>? gates = null, GenerationLifecycleOptions? options = null)
    {
        Time = new MutableTimeProvider(ReindexFixtures.Start);
        Generations = new InMemoryIndexGenerationRegistry("docs", Time);
        Pointer = new InMemoryActiveGenerationPointer();
        Provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        Erasures = new InMemoryErasureTombstoneLog();
        Documents = new InMemoryDocumentRegistry(Time);
        Lifecycle = new IndexGenerationLifecycle(Generations, Pointer, Provisioner, Erasures, Documents, gates, options, Time);
        Commands = new ReindexCommands(Lifecycle, Generations, Pointer, Provisioner, Documents, _ => ReindexFixtures.Embedder(), time: Time);
    }

    public MutableTimeProvider Time { get; }

    public InMemoryIndexGenerationRegistry Generations { get; }

    public InMemoryActiveGenerationPointer Pointer { get; }

    public InMemoryGenerationIndexProvisioner Provisioner { get; }

    public InMemoryErasureTombstoneLog Erasures { get; }

    public InMemoryDocumentRegistry Documents { get; }

    public IndexGenerationLifecycle Lifecycle { get; }

    public ReindexCommands Commands { get; }

    /// <summary>Discover, build, validate and publish one generation of the corpus.</summary>
    public async Task<IndexGeneration> PublishedAsync(params (string Id, string Text)[] corpus)
    {
        var generation = await Commands.DiscoverAsync(ReindexFixtures.Spec);
        await Commands.BuildAsync(generation.Id, ReindexFixtures.Source(corpus.Length == 0 ? ReindexFixtures.Corpus : corpus));
        var validated = await Commands.ValidateAsync(generation.Id);
        Assert.Equal(IndexGenerationState.Ready, validated.State);
        return await Commands.PublishAsync(generation.Id);
    }
}
