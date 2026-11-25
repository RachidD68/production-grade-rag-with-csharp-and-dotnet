using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Core.Abstractions;

/// <summary>
/// An optional capability of an <see cref="IVectorStore"/>: read EVERY row a filter
/// matches, page after page, with the store's own cursor (Qdrant scroll, a keyset
/// query in PostgreSQL, a full pass in memory). A similarity search returns at most
/// one page; a scroll is exhaustive.
/// </summary>
/// <remarks>
/// The GDPR erasure stores use it to erase and verify without depending on what one
/// probe page shows. A store without it is probed by search, and a probe page that
/// comes back full of rows the subject does not own is reported as inconclusive
/// rather than verified.
/// </remarks>
public interface IVectorStoreScroll
{
    /// <summary>Every row that matches <paramref name="filter"/> (<see langword="null"/> = every row), in a stable order.</summary>
    IAsyncEnumerable<DocumentChunk> ScrollAsync(MetadataFilter? filter = null, CancellationToken cancellationToken = default);
}
