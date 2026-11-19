using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;

namespace SmartDocs.UnitTests.Generations;

/// <summary>A temporary folder deleted at the end of the test.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder() =>
        Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "smartdocs-generations", Guid.NewGuid().ToString("N"))).FullName;

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // best effort: a handle still closing must not fail the test
        }
    }
}

internal static class GenerationFixtures
{
    public static readonly DateTimeOffset Start = new(2026, 11, 19, 8, 0, 0, TimeSpan.Zero);

    public static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile("hashing-256", 3, "cosine"),
        "recursive-512",
        [new ParserIdentity("markdown-frontmatter", "2.0.0")],
        "in-memory/brute-force/v1");

    public static readonly float[] Vector = [1f, 0f, 0f];

    /// <summary>The state path that reaches <paramref name="state"/> from Discovered.</summary>
    public static IndexGenerationState[] PathTo(IndexGenerationState state) => state switch
    {
        IndexGenerationState.Discovered => [],
        IndexGenerationState.Preparing => [IndexGenerationState.Preparing],
        IndexGenerationState.Validating => [IndexGenerationState.Preparing, IndexGenerationState.Validating],
        IndexGenerationState.Ready => [IndexGenerationState.Preparing, IndexGenerationState.Validating, IndexGenerationState.Ready],
        IndexGenerationState.Published => [.. PathTo(IndexGenerationState.Ready), IndexGenerationState.Published],
        IndexGenerationState.Retired => [.. PathTo(IndexGenerationState.Ready), IndexGenerationState.Retired],
        IndexGenerationState.Collected => [.. PathTo(IndexGenerationState.Retired), IndexGenerationState.Collected],
        IndexGenerationState.Failed => [IndexGenerationState.Preparing, IndexGenerationState.Failed],
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static async Task<IndexGeneration> DriveAsync(IIndexGenerationRegistry registry, IndexGeneration generation, IndexGenerationState state)
    {
        foreach (var next in PathTo(state))
        {
            generation = await registry.TransitionAsync(generation.Id, next, generation.Revision, "test path to " + state);
        }
        return generation;
    }

    /// <summary>
    /// Write one published single-chunk document into a generation: the row stamped with
    /// tenant, version and generation, and its Prepared, Validated, Published registry record.
    /// </summary>
    public static async Task SeedDocumentAsync(
        IDocumentRegistry documents,
        IVectorStore store,
        string generationId,
        string tenantId,
        string documentId,
        string text,
        DateTimeOffset observedUtc,
        long sourceSequence = 1,
        int chunkCount = 1)
    {
        var version = $"v{sourceSequence}";
        var revision = new DocumentRevision(
            tenantId, documentId, sourceSequence, version, new string('a', 64), $"file:///{documentId}.md",
            new ParserIdentity("markdown-frontmatter", "2.0.0"), null, "Internal", observedUtc);
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + documentId)
        {
            TenantId = tenantId,
            DocumentVersion = version,
            IndexGeneration = generationId,
        };

        List<DocumentChunk> chunks = [];
        for (var i = 0; i < chunkCount; i++)
        {
            var chunkText = chunkCount == 1 ? text : $"{text} (part {i})";
            chunks.Add(new DocumentChunk($"{documentId}#{i}", documentId, i, chunkText, 0, chunkText.Length, metadata));
        }
        await store.UpsertAsync(chunks.Select(c => new EmbeddedChunk(c, Vector, "hashing-256")));

        var key = new DocumentKey(generationId, tenantId, documentId);
        var existing = await documents.GetAsync(key);
        var expected = existing?.Revision ?? 0;
        var manifest = chunks
            .Select(c => new ChunkManifestEntry(c.ChunkId, c.StorageKey, new string('b', 64), new EvidenceLocator(c.StartCharOffset, c.EndCharOffset)))
            .ToList();
        var prepared = await documents.RecordPreparedAsync(key, new RevisionEntry(revision, PublicationState.Prepared, manifest, observedUtc), expected);
        Assert.True(prepared.Succeeded, prepared.Conflict);
        var validated = await documents.SetStateAsync(key, version, PublicationState.Validated, prepared.Revision);
        Assert.True(validated.Succeeded, validated.Conflict);
        var published = await documents.PublishAsync(key, version, validated.Revision);
        Assert.True(published.Succeeded, published.Conflict);
    }

    public static async Task<IReadOnlyList<string>> TextsAsync(IVectorStore store) =>
        [.. (await store.SearchAsync(Vector, 100)).Select(r => r.Chunk.Text)];
}
