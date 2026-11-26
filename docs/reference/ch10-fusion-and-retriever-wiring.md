# Fusion strategies, over-fetch constants and retriever wiring

Companion reference for the book chapter *Dense, Lexical, and Hybrid Retrieval*. The chapter
keeps the decision (dense, lexical or hybrid), the failure modes (pairwise RRF folding, floors on
fused scores) and the measurement (`samples/RetrieverEval`). This page keeps the member-level
detail it points to.

## Over-fetch constants

Each retriever fixes its own over-fetch factor in code; tuning it means changing that line.

| Retriever | Candidates per leg | Where |
|---|---|---|
| `HybridRetriever` (in process) | `Math.Max(topK * 2, topK + 5)` | `src/SmartDocs.Retrieval/HybridRetriever.cs` |
| `QdrantHybridRetriever` (native) | `topK * CandidateMultiplier`, `CandidateMultiplier = 4` (private const) | `src/SmartDocs.Retrieval/Hybrid/QdrantHybridRetriever.cs` |
| `PostgresHybridRetriever` (native) | its own CTE depths; RRF constant 60 in SQL | `src/SmartDocs.Retrieval/Hybrid/PostgresHybridRetriever.cs` |

The `+5` floor in `HybridRetriever` keeps headroom when `topK` is 1 or 2, where a flat double
would leave fusion almost nothing to disagree about.

## `FusionService`

`src/SmartDocs.Retrieval/Hybrid/FusionService.cs` selects a strategy with the `FusionStrategy`
enum (`Rrf`, `Weighted`, `Cascade`) behind one `Fuse(a, b, topK)` shape. Its `Rrf` branch
delegates to `RrfMerger`.

```csharp
// from src/SmartDocs.Retrieval/Hybrid/FusionService.cs
public FusionService(
    FusionStrategy strategy = FusionStrategy.Rrf,
    double weightA = 0.5,
    double weightB = 0.5,
    int cascadeFloorCount = 3,
    int rrfK = 60)
// ...
private IReadOnlyList<RetrievalResult> Cascade(
    IReadOnlyList<RetrievalResult> a,
    IReadOnlyList<RetrievalResult> b,
    int topK) => a.Count >= CascadeFloorCount
        ? [.. a.Take(topK)]
        : Rrf(a, b, topK);
```

- `Weighted` min-max normalizes each leg's scores into [0, 1] (`NormalizeScores`) and blends them
  with `WeightA` / `WeightB`. Use it only when both legs' scores are calibrated.
- `Cascade` returns the first list unchanged when it has at least `CascadeFloorCount` hits
  (default 3). With the default, a dense list of three hits never consults the lexical leg.

## `RetrieverModeFactory`

Selects a leg from configuration: `dense`, `sparse` or `hybrid` (case-insensitive); anything else
throws with the supported list.

```csharp
// from src/SmartDocs.Retrieval/RetrieverModeFactory.cs
return mode.Trim().ToLowerInvariant() switch
{
    "dense" => dense,
    "sparse" => sparse,
    "hybrid" => new HybridRetriever(dense, sparse, merger),
    _ => throw new ArgumentException(
        $"Unknown retriever mode '{mode}'. Supported modes: {string.Join(", ", SupportedModes)}.",
        nameof(mode)),
};
// ... the overload for multi-tenant hosts adds the exit check:
var selected = Create(mode, dense, sparse, merger);
return ReferenceEquals(selected, dense) || selected is AuthorizingRetriever
    ? selected
    : new AuthorizingRetriever(selected, accessor, guard);
```

`SparseRetriever` keeps its own in-process index outside the authorized store, so `sparse` and
`hybrid` are wrapped in `AuthorizingRetriever`, whose `Strategy` gains `+authorized`. The fused
output is checked once, after fusion: a denied lexical-only hit is dropped and the caller can
receive fewer than `topK` results.

## Native hybrid registration

`services.AddSmartDocsHybridRetriever("qdrant" | "postgres" | "azure", HybridRetrieverOptions)`
(`src/SmartDocs.Retrieval/DependencyInjection/ServiceCollectionExtensions.cs`):

- registers through `AddSmartDocsAuthorizingRetriever`, so the native query receives the
  `IRetrievalContextAccessor` (base filter and pinned physical index) and the output is wrapped
  in `AuthorizingRetriever`;
- requires an `IDisclosureGuard` in the container; without one the retriever does not resolve
  (deny by default);
- throws `InvalidOperationException` at registration when the backend's required options are
  missing (for example `QdrantCollectionName`, `PostgresConnectionString`, `AzureEndpoint`);
- for `qdrant`, also registers `QdrantHybridVectors`, so the API's
  `QdrantGenerationIndexProvisioner` creates hybrid collections (named dense and sparse vectors).

### Reindex-built Qdrant generations (updated 2026-11-26)

`ReindexBackend.Select` (`src/SmartDocs.Operations/Generations/ReindexBackend.cs`) discovers new
Qdrant generations in the hybrid layout by default: the spec's `IndexFormatVersion` is
`qdrant/hybrid/v1`, and `QdrantGenerationIndexProvisioner` creates and opens such a generation
with the named `dense` vector and the IDF-weighted `sparse` vector that `QdrantHybridRetriever`
queries. `--qdrant-layout dense` keeps one unnamed vector. A generation recorded with a non-hybrid
format (built with `--qdrant-layout dense`, or before the hybrid default) still opens as dense,
and the hybrid retriever cannot read it; keep in-process fusion over those. The hybrid generation
path passed the live Qdrant 1.19.1 runs of 2026-11-25 and 2026-11-26
(`docs/qualification/live-matrix-2026-11-26.md`). See `docs/production-readiness.md` for the
full limitations table.
