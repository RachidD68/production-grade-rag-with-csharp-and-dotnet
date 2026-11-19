using System.Globalization;
using System.Text.RegularExpressions;
using SmartDocs.Core.Documents;

namespace SmartDocs.Ingestion.Indexing;

/// <summary>
/// Identity scheme for the rows an <see cref="IIndexingStrategy"/> writes.
///
/// <para>
/// Every vector store keys a row by <see cref="DocumentChunk.ChunkId"/>: the
/// in-memory store replaces on a matching id, Qdrant derives the point id
/// from it and Azure AI Search encodes it into the document key. A strategy
/// that fans one chunk out to N embedded rows (query indexing writes one row
/// per generated question) therefore has to give every row its own id, or the
/// rows overwrite each other and only the last one survives.
/// </para>
///
/// <para>
/// A <em>representation</em> is a copy of the parent chunk (same text,
/// document id and metadata, so a hit is directly usable as context) whose
/// id is <c>{parentChunkId}::{strategy}:{ordinal}</c>, for example
/// <c>hr-remote#0::query:2</c>. The parent id stays recoverable from the
/// stored id alone, so the scheme works in every <c>IVectorStore</c> without a
/// schema change: <see cref="ParentChunkIdOf"/> reads it back and
/// <see cref="CollapseToParents"/> folds the hits of one parent into a single
/// result carrying the parent's id. The chunk strategy embeds the chunk
/// itself and keeps the chunk's own id.
/// </para>
/// </summary>
public static partial class IndexedRepresentation
{
    /// <summary>The separator between the parent chunk id and the representation suffix.</summary>
    public const string Separator = "::";

    [GeneratedRegex(@"::(?<strategy>[a-z][a-z0-9\-]*):(?<ordinal>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex RepresentationSuffix();

    /// <summary>
    /// The stable id of representation <paramref name="ordinal"/> of the chunk
    /// <paramref name="parentChunkId"/> under <paramref name="strategy"/>.
    /// Deterministic, so re-indexing the same chunk overwrites the same rows.
    /// </summary>
    /// <param name="parentChunkId">The source chunk's <see cref="DocumentChunk.ChunkId"/>.</param>
    /// <param name="strategy">
    /// The strategy name (<see cref="IIndexingStrategy.Strategy"/>): lower-case
    /// letters, digits and hyphens, starting with a letter.
    /// </param>
    /// <param name="ordinal">Zero-based index of the representation within the chunk's fan-out.</param>
    public static string IdFor(string parentChunkId, string strategy, int ordinal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentChunkId);
        ArgumentException.ThrowIfNullOrWhiteSpace(strategy);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        var id = string.Create(CultureInfo.InvariantCulture, $"{parentChunkId}{Separator}{strategy}:{ordinal}");
        if (!RepresentationSuffix().IsMatch(id))
        {
            throw new ArgumentException(
                "Strategy names must be lower-case letters, digits and hyphens, starting with a letter.",
                nameof(strategy));
        }
        return id;
    }

    /// <summary>
    /// A copy of <paramref name="parent"/> keyed as representation
    /// <paramref name="ordinal"/> under <paramref name="strategy"/>. Text,
    /// document id, offsets, metadata and provenance are the parent's; only
    /// <see cref="DocumentChunk.ChunkId"/> changes.
    /// </summary>
    /// <param name="parent">The source chunk.</param>
    /// <param name="strategy">The strategy name (see <see cref="IdFor"/>).</param>
    /// <param name="ordinal">Zero-based index of the representation within the chunk's fan-out.</param>
    public static DocumentChunk For(DocumentChunk parent, string strategy, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return parent with { ChunkId = IdFor(parent.ChunkId, strategy, ordinal) };
    }

    /// <summary>
    /// The parent chunk id of a stored row: the part before the
    /// representation suffix, or <paramref name="chunkId"/> itself when the row
    /// is a plain chunk (chunk strategy, or rows written before this scheme).
    /// </summary>
    /// <param name="chunkId">A stored row's <see cref="DocumentChunk.ChunkId"/>.</param>
    public static string ParentChunkIdOf(string chunkId)
    {
        ArgumentNullException.ThrowIfNull(chunkId);
        var m = RepresentationSuffix().Match(chunkId);
        return m.Success && m.Index > 0 ? chunkId[..m.Index] : chunkId;
    }

    /// <summary>Whether <paramref name="chunkId"/> carries a representation suffix.</summary>
    /// <param name="chunkId">A stored row's <see cref="DocumentChunk.ChunkId"/>.</param>
    public static bool IsRepresentation(string chunkId) =>
        !string.Equals(ParentChunkIdOf(chunkId), chunkId, StringComparison.Ordinal);

    /// <summary>
    /// The ids <paramref name="strategy"/> would write for ordinals
    /// <c>0..maxRepresentations-1</c> of <paramref name="parentChunkId"/>.
    /// <see cref="Core.Abstractions.IVectorStore.DeleteAsync"/> deletes by row
    /// id, so deleting a parent chunk id alone no longer removes its
    /// representations; pass these ids as well (deleting an id that was never
    /// written is a no-op in the shipped stores).
    /// </summary>
    /// <param name="parentChunkId">The source chunk's id.</param>
    /// <param name="strategy">The strategy name.</param>
    /// <param name="maxRepresentations">Upper bound on the fan-out (e.g. <see cref="QueryIndexingStrategy.QuestionsPerChunk"/>).</param>
    public static IEnumerable<string> CandidateIdsFor(string parentChunkId, string strategy, int maxRepresentations)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRepresentations);
        for (var i = 0; i < maxRepresentations; i++)
        {
            yield return IdFor(parentChunkId, strategy, i);
        }
    }

    /// <summary>
    /// Fold search hits back onto their parent chunks: one result per parent row,
    /// scored by its best-matching representation (max), carrying the parent's
    /// <see cref="DocumentChunk.ChunkId"/>, ordered by score descending (ties
    /// keep first-seen order). Plain chunk hits pass through unchanged apart
    /// from de-duplication.
    /// </summary>
    /// <remarks>
    /// A parent is identified by (<see cref="DocumentMetadata.TenantId"/>, parent chunk id,
    /// <see cref="DocumentMetadata.DocumentVersion"/>), the components of its
    /// <see cref="StorageKey"/>: two tenants can both own <c>doc-1#0</c>, and two versions
    /// of it coexist between publish and collect, so folding by the chunk id alone would
    /// merge rows that are different evidence. Only the chunk id is parsed; a
    /// <see cref="StorageKey"/> is a struct and cannot be passed where a chunk id is expected.
    /// </remarks>
    /// <param name="hits">Raw hits from a vector store, in any order.</param>
    /// <param name="topK">Optional cap on the number of parents returned.</param>
    public static IReadOnlyList<RetrievalResult> CollapseToParents(IEnumerable<RetrievalResult> hits, int? topK = null)
    {
        ArgumentNullException.ThrowIfNull(hits);
        if (topK is { } k)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        }

        var best = new Dictionary<StorageKey, (RetrievalResult Result, int FirstSeen)>();
        var seen = 0;
        foreach (var hit in hits)
        {
            var parentId = ParentChunkIdOf(hit.Chunk.ChunkId);
            var parentKey = new StorageKey(hit.Chunk.Metadata.TenantId, parentId, hit.Chunk.Metadata.DocumentVersion);
            if (best.TryGetValue(parentKey, out var current))
            {
                if (hit.Score > current.Result.Score)
                {
                    best[parentKey] = (ToParent(hit, parentId), current.FirstSeen);
                }
            }
            else
            {
                best[parentKey] = (ToParent(hit, parentId), seen);
            }
            seen++;
        }

        IEnumerable<RetrievalResult> ordered = best.Values
            .OrderByDescending(v => v.Result.Score)
            .ThenBy(v => v.FirstSeen)
            .Select(v => v.Result);
        if (topK is { } cap)
        {
            ordered = ordered.Take(cap);
        }
        return ordered.ToList();
    }

    private static RetrievalResult ToParent(RetrievalResult hit, string parentId) =>
        string.Equals(hit.Chunk.ChunkId, parentId, StringComparison.Ordinal)
            ? hit
            : hit with { Chunk = hit.Chunk with { ChunkId = parentId } };
}
