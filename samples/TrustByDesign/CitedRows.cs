using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace RagInDotNet.Samples.TrustByDesign;

/// <summary>The cited rows as a chunk lookup holds them now, for a replay.</summary>
internal static class CitedRows
{
    /// <summary>
    /// The current row of each citation: an erased row is simply absent. A lookup keyed by
    /// chunk id alone may return a newer version of the chunk (or another tenant's row with
    /// the same id), so a row is replayed only when its <see cref="DocumentChunk.StorageKey"/>
    /// is the one the citation pinned, as <c>ComplianceDashboard.ReplayAsync</c> does.
    /// </summary>
    public static async Task<IReadOnlyList<RetrievalResult>> CurrentAsync(
        IChunkLookup lookup, IReadOnlyList<Citation> citations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(citations);
        var rows = new List<RetrievalResult>();
        foreach (var citation in citations)
        {
            var pinned = new StorageKey(citation.TenantId, citation.ChunkId, citation.DocumentVersion);
            if (await lookup.GetByIdAsync(citation.ChunkId, cancellationToken).ConfigureAwait(false) is { } chunk
                && chunk.StorageKey == pinned)
            {
                rows.Add(new RetrievalResult(chunk, 1.0));
            }
        }
        return rows;
    }
}
