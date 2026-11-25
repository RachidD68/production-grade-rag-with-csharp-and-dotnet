# Chapter 8 reference: vector store notes and recorded runs

Companion to *Vector Indexes and Storage Decisions* (second edition, Chapter 8).
The chapter teaches HNSW and its knobs, the `IVectorStore` port, storage keys,
filtered ANN, the conformance suite, quantization and how to measure. This page
holds the engine-version detail, the key-encoding code and the runs behind the
chapter's printed numbers.

## Qdrant feature notes by release

These are Qdrant's own release notes as summarized at the time of writing.
Check the release notes of the server you run; the companion repo pins
`Qdrant.Client` 1.20.0 (see `Directory.Packages.props` and ADR-0018).

- **Memory tiers (1.19).** The `on_disk` and `always_ram` flags were replaced by
  three tiers: pinned (never evicted), cached (on disk, page cache warmed at
  startup) and cold (read lazily). In `Qdrant.Client` the `Memory.Pinned` enum
  replaces the retired `AlwaysRam` flag.
- **Tiers for the ID tracker (1.20).** 1.20 extended the tiers to the ID
  tracker (the map from point ids to internal offsets, historically about 52
  bytes per point in RAM) and made inline vectors follow the HNSW index's tier,
  which can raise RAM use on upgrade. Check node memory before and after.
- **Search API.** 1.19 dropped the deprecated search endpoints from its REST
  (OpenAPI) specification and deprecated them in gRPC (per the 1.19.0 release
  notes, checked 2026-11-25). SmartDocs searches through `QueryAsync` (the
  Universal Query API), not the obsolete `SearchAsync` overload.
- **ACORN (1.16 and later).** An opt-in, per-query filtered-search mode for
  filters the payload index cannot help with: when a neighbor is filtered out,
  it also examines neighbors of neighbors. In Qdrant's benchmark it cost about
  four times the latency of filterable HNSW at similar recall.
- **TurboQuant (1.18 and later).** Rotation-based quantization to a few bits
  per dimension; defaults to 4 bits (`bits4`, about 8 times smaller). 1.20 added
  `bits8` (about 4 times smaller).
- **TurboQuant storage datatypes.** 1.19 introduced `turbo4`, which stores
  vectors only as 4-bit codes, so there is nothing to rescore against. 1.20
  added `turbo16` (2 bytes per dimension; Qdrant reports recall@10 within 0.001
  of float32 on its 12 benchmark datasets) and `turbo8` (1 byte per dimension).
  These are Qdrant's published numbers, not a SmartDocs measurement.
- **BM25 (1.20).** BM25 scoring on a full-text payload index.

The SmartDocs Qdrant adapter exposes only scalar int8 quantization
(`useScalarQuantization`, off by default). It does not expose TurboQuant.

## How each adapter encodes the point key

`StorageKey.ToPointKey()` is the chunk id for an unstamped row and a SHA-256
digest of tenant, chunk id and version for a stamped one. Each backend then
encodes it in the form it accepts:

- **Qdrant** accepts a UUID or an unsigned 64-bit id, so the adapter hashes the
  point key into a deterministic `Guid`:

  ```csharp
  // from src/SmartDocs.Retrieval/VectorStores/QdrantVectorStore.cs
  internal static PointId ToPointId(string pointKey)
  {
      // Qdrant accepts UUID or u64. We hash the point key into a deterministic Guid.
      var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(pointKey));
      var guid = new Guid(bytes.AsSpan(0, 16));
      return new PointId { Uuid = guid.ToString() };
  }
  ```

- **Azure AI Search** base64url-encodes the point key, because its document
  keys cannot contain a `#`.

## Microsoft.Extensions.VectorData history

`Microsoft.Extensions.VectorData` went GA on 21 May 2025 and renamed several
preview types (the preview `IVectorStore` became the `VectorStore` class), so
older samples use names that no longer compile. SmartDocs uses MEVD in one
place: Agent Framework's `ChatHistoryMemoryProvider` needs an MEVD
`VectorStore`, so `src/SmartDocs.Agents/Memory/SmartDocsChatHistoryMemory.cs`
builds one from the `CommunityToolkit.VectorData.InMemory` connector:

```csharp
new InMemoryVectorStore(new InMemoryVectorStoreOptions { EmbeddingGenerator = embeddingGenerator ?? new HashingEmbeddingGenerator() })
```

That `InMemoryVectorStore` shares its class name with SmartDocs' own adapter
but lives in a different namespace and implements a different abstraction.

## The Qdrant conformance fixture

Each live-service fixture derives from `VectorStoreConformance`
(`tests/SmartDocs.TestSupport/VectorStoreConformance.cs`), supplies a fresh
store, and declares one gated test per shared case:

```csharp
// from tests/SmartDocs.IntegrationTests/Qdrant/QdrantVectorStoreConformanceTests.cs
[Trait("Category", "RealQdrant")]
public sealed class QdrantVectorStoreConformanceTests : VectorStoreConformance, IDisposable
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    // ...
    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        var store = new QdrantVectorStore(_client, $"smartdocs-conformance-{Guid.NewGuid():N}", Dimensions);
        await store.EnsureCollectionExistsAsync();
        return store;
    }
    // ...
    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Tenant_prefilter_draws_top_k_from_the_tenant() => TenantPrefilterDrawsTopKFromTheTenant();
    // ...
}
```

## Recorded runs behind the chapter

Machine: Windows 11 Pro, i7-4790 (4 cores / 8 threads), 24 GB RAM, .NET SDK
11.0.100 building `net10.0`, CodeSample `edition-2` at `7ad2878`.

**Qdrant gated tests, 2026-11-22**, against a local Qdrant **1.19.1** (native
binary, fresh storage directory), `RUN_QDRANT_INTEGRATION=1`:

- `dotnet test tests/SmartDocs.IntegrationTests -c Release --filter "FullyQualifiedName~QdrantVectorStoreConformanceTests"`:
  6 passed, 0 failed, 0 skipped.
- The same with `--filter "FullyQualifiedName~Qdrant"`: 26 passed, 0 failed.
- The fixture's own commit (`911743c`, 2026-11-19) records an earlier run
  against Qdrant 1.19.1: 9 passed (the six conformance cases and three
  generation fixtures).
- No run against a Qdrant 1.20 server is recorded for these fixtures.

Note: on Windows, a Qdrant storage path under a long temp directory failed every
write with `Gridstore IO error: The system cannot find the path specified`.
A short path (`C:\Temp\...`) worked.

**`samples/VectorDbComparison`, 2026-11-22** (1,000 chunks, 128 dimensions, 25
gold queries, recall@10):

| Run | Store | recall@10 | p50 (ms) | p95 (ms) |
|---|---|---:|---:|---:|
| Offline | InMemory | 100.0% | 1.15 | 5.23 |
| Offline | InMemory | 100.0% | 1.14 | 5.22 |
| With Qdrant 1.19.1 (1) | InMemory | 100.0% | 1.11 | 4.43 |
| With Qdrant 1.19.1 (1) | Qdrant | 100.0% | 1.62 | 2.84 |
| With Qdrant 1.19.1 (2) | InMemory | 100.0% | 1.22 | 6.15 |
| With Qdrant 1.19.1 (2) | Qdrant | 100.0% | 1.50 | 2.40 |

The Qdrant runs followed the gated test run, so the server and its page cache
were warm.
