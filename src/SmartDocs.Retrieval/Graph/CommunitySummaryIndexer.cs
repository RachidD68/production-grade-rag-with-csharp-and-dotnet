using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Persists eager-GraphRAG community summaries into an <see cref="IVectorStore"/>
/// so they become first-class retrieval targets. Each
/// <see cref="GraphRagPipeline.CommunitySummary"/> is embedded and upserted as a
/// synthetic <see cref="DocumentChunk"/>; a normal vector query then ranks the
/// community summaries alongside (or instead of) raw chunks — this is how
/// GraphRAG answers global "what are the themes?" questions that no single chunk
/// contains.
/// </summary>
public sealed class CommunitySummaryIndexer
{
    private const string DocumentIdPrefix = "community/";

    private readonly IEmbeddingService _embeddings;
    private readonly IVectorStore _store;

    /// <summary>Create the indexer over an embedding service and a vector store.</summary>
    /// <param name="embeddings">Embeds each community summary for vector search.</param>
    /// <param name="store">The destination vector store the summaries are upserted into.</param>
    public CommunitySummaryIndexer(IEmbeddingService embeddings, IVectorStore store)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(store);
        _embeddings = embeddings;
        _store = store;
    }

    /// <summary>
    /// Embed and upsert each summary as a synthetic chunk
    /// (<c>ChunkId = community/{CommunityId}#0</c>,
    /// <c>DocumentId = community/{CommunityId}</c>, the same id as its metadata,
    /// <c>DocumentType = "GraphSummary"</c>). One synthetic document per
    /// community, so anything that keys citation or cache invalidation on the
    /// document id sees each community separately.
    /// The summary text is augmented with the member entity types and names so
    /// the embedding — and any later citation — carries the community's roster.
    /// The chunk's metadata comes from <see cref="GraphProvenance.DeriveMetadata"/>
    /// over the members: the most restrictive confidentiality level among them
    /// (unknown ⇒ <c>Confidential</c>), office / silo only when all agree.
    /// </summary>
    public async Task IndexSummariesAsync(
        IReadOnlyList<GraphRagPipeline.CommunitySummary> summaries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(summaries);

        foreach (var summary in summaries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var memberLine = string.Join(", ", summary.Members.Select(m => $"{m.Type}: {m.Name}"));
            var text = string.IsNullOrEmpty(memberLine)
                ? summary.Summary
                : $"{summary.Summary}\n\nMembers: {memberLine}";

            // The summary inherits the most restrictive classification of its
            // members (unknown => Confidential) — never a fixed label.
            var documentId = DocumentIdPrefix + summary.CommunityId;
            var meta = GraphProvenance.DeriveMetadata(
                summary.Members,
                id: documentId,
                documentType: "GraphSummary",
                author: "graph-rag",
                title: $"Community {summary.CommunityId}");

            var chunk = new DocumentChunk(
                ChunkId: documentId + "#0",
                DocumentId: documentId,
                ChunkIndex: 0,
                Text: text,
                StartCharOffset: 0,
                EndCharOffset: text.Length,
                Metadata: meta);

            var embedded = await _embeddings.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false);
            await _store.UpsertAsync([embedded], cancellationToken).ConfigureAwait(false);
        }
    }
}
