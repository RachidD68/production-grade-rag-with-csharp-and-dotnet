# Indexing strategies: cost knobs and pipeline routing

Companion reference for the book chapter *Indexing Representations and Parent Evidence*.
The chapter keeps the decision (which text to embed, which text to return), the failure mode
(representation rows overwriting each other) and the measurement (the `IndexingStrategies`
sample). This page keeps the lower-level detail the chapter points to.

Source: `src/SmartDocs.Ingestion/Indexing/`.

## Cost knobs per strategy

Indexing strategies are mostly a one-time index-time cost. Query indexing adds a little
query-time cost because the parent-resolving store over-fetches.

| Knob | `chunk` | `sub-chunk` | `summary` | `query` |
|---|---|---|---|---|
| LLM calls per chunk (index time) | 0 | 0 | 1 | 1 (that one call returns N questions) |
| Embedding calls per chunk (index time) | 1 | 1 | 1 | N (`QuestionsPerChunk`, default 3) |
| Stored rows per chunk | 1 | 1 | 1 | N |
| Raw hits per query through `ParentResolvingVectorStore` | topK x over-fetch factor, doubled while the fold comes up short, capped at topK x 64 | same | same | same |

Notes:

- Each representation row stores the parent's full text as well as its own vector, so the
  storage multiplier applies to payload bytes too: three question rows is roughly three times
  the payload of one chunk row.
- `ParentResolvingVectorStore(IVectorStore inner, int overFetchFactor = 4)`; the factor must be
  between 1 and `MaxOverFetchMultiplier` (64). Pass the strategy's fan-out (the sample does).
- The question-generation chat calls dominate index-time spend; embedding short questions is
  cheap. Take both rates from your provider's current price page; no price is recorded here.

## How `IndexingPipeline` routes a chunk

`IndexingPipelineBuilder` maps file extensions (case-insensitive) to strategies and falls back
to a default (`ChunkIndexingStrategy` unless `Default(...)` is called). `Build()` returns an
`IndexingPipeline`, whose routing is:

```csharp
// from src/SmartDocs.Ingestion/Indexing/IndexingPipelineBuilder.cs
public IAsyncEnumerable<IndexedItem> IndexAsync(
    DocumentChunk chunk,
    string sourcePath,
    CancellationToken cancellationToken = default)
{
    ArgumentNullException.ThrowIfNull(chunk);
    ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
    var ext = Path.GetExtension(sourcePath);
    var strategy = !string.IsNullOrEmpty(ext) && _byExtension.TryGetValue(ext, out var s) ? s : _default;
    return strategy.IndexAsync(chunk, cancellationToken);
}
```

A path with no extension, or an extension with no mapping, goes to the default strategy. The
write side never needs to know which strategy ran: the representation id carries it.

## Deleting representation rows

*Added 2026-11-25; the chapter keeps the rule (stamped rows are deleted by storage key) and points here for the members.*

`IndexedRepresentation.CandidateIdsFor` enumerates every id a strategy can have written for a
parent. It is complete because `QueryIndexingStrategy` caps its ordinals at `QuestionsPerChunk`.

```csharp
// from src/SmartDocs.Ingestion/Indexing/IndexedRepresentation.cs
public static IEnumerable<string> CandidateIdsFor(string parentChunkId, string strategy, int maxRepresentations)
{
    ArgumentOutOfRangeException.ThrowIfNegative(maxRepresentations);
    for (var i = 0; i < maxRepresentations; i++)
    {
        yield return IdFor(parentChunkId, strategy, i);
    }
}
```

`IVectorStore.DeleteAsync` takes chunk ids and matches unstamped rows only (no tenant, no
version), so use `CandidateIdsFor` with `DeleteAsync` for unstamped rows. Stamped rows are
addressed by full key; `ParentResolvingVectorStore` passes that call straight through:

```csharp
// from src/SmartDocs.Ingestion/Indexing/ParentResolvingVectorStore.cs
public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default) =>
    _inner.DeleteByStorageKeyAsync(keys, cancellationToken);
```

`DocumentChunk` exposes the key the stores write under:

```csharp
// from src/SmartDocs.Core/Documents/DocumentChunk.cs
public StorageKey StorageKey => new(Metadata.TenantId, ChunkId, Metadata.DocumentVersion);
```
