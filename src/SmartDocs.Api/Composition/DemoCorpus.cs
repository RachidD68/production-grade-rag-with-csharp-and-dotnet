using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Api.Composition;

/// <summary>
/// The five Chapter 1 HR snippets the <c>in-memory-demo</c> backend serves. Each
/// snippet is its own single-chunk document, so its chunk spans the whole text
/// (<c>StartCharOffset</c> 0, <c>EndCharOffset</c> = text length) and a
/// document-level metric counts it once. Where a snippet states the same policy as
/// <c>tools/eval-runner/EvalCorpus.cs</c>, it uses the same document id and the same
/// figures (parental leave: sixteen weeks).
/// </summary>
public static class DemoCorpus
{
    private static readonly (string DocumentId, string Title, string Text)[] Snippets =
    [
        ("hr-vacation", "Annual Vacation Policy",
            "Employees at the Montreal office receive 20 paid vacation days per fiscal year, accrued monthly."),
        ("hr-sick", "Sick Leave Policy",
            "Sick leave is unlimited for employees in good standing; please notify your manager within 24 hours."),
        ("hr-remote", "Remote Work Policy",
            "Remote work is allowed up to 3 days per week with prior manager approval."),
        ("hr-reviews", "Performance Review Cycle",
            "Annual performance reviews occur in March; salary adjustments take effect on May 1."),
        ("hr-parental", "Parental Leave Policy",
            "Parental leave provides 16 weeks of fully paid time off, available to all primary and secondary caregivers."),
    ];

    /// <summary>Build the demo chunks: one document per snippet, offsets covering the whole text.</summary>
    public static IReadOnlyList<DocumentChunk> BuildChunks()
    {
        var chunks = new List<DocumentChunk>(Snippets.Length);
        foreach (var (documentId, title, text) in Snippets)
        {
            var metadata = new DocumentMetadata(
                Id: documentId, Silo: "hr-policies", Department: "HR", Office: "Montreal",
                ConfidentialityLevel: "Internal", DocumentType: "Policy", FiscalYear: 2026,
                Author: "SmartDocs", LastModified: new DateOnly(2026, 1, 1), Title: title);
            chunks.Add(new DocumentChunk(
                ChunkId: $"{documentId}#0", DocumentId: documentId, ChunkIndex: 0, Text: text,
                StartCharOffset: 0, EndCharOffset: text.Length, Metadata: metadata));
        }
        return chunks;
    }
}

/// <summary>
/// An <see cref="IVectorStore"/> that embeds and upserts <see cref="DemoCorpus"/>
/// into its inner store on first use. Seeding is asynchronous and lazy, so startup
/// never blocks on (or fails because of) the embedding provider; concurrent first
/// requests seed once.
/// </summary>
internal sealed class DemoSeededVectorStore : IVectorStore, IDisposable
{
    private readonly IVectorStore _inner;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly string _embeddingModel;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _seeded;

    public DemoSeededVectorStore(
        IVectorStore inner,
        IEmbeddingGenerator<string, Embedding<float>> embeddings,
        string embeddingModel)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(embeddings);
        _inner = inner;
        _embeddings = embeddings;
        _embeddingModel = embeddingModel;
    }

    public string CollectionName => _inner.CollectionName;

    public async Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        await _inner.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        await _inner.UpsertAsync(chunks, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.SearchAsync(queryVector, topK, filter, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        await _inner.DeleteAsync(chunkIds, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _gate.Dispose();

    private async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        if (_seeded)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_seeded)
            {
                return;
            }

            var chunks = DemoCorpus.BuildChunks();
            var vectors = await _embeddings
                .GenerateAsync(chunks.Select(c => c.Text), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            // Record the configured model as provenance, not a provider literal.
            var embedded = chunks.Select((c, i) => new EmbeddedChunk(c, vectors[i].Vector, _embeddingModel)).ToList();
            await _inner.UpsertAsync(embedded, cancellationToken).ConfigureAwait(false);
            _seeded = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
