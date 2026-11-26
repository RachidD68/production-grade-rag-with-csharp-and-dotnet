# Chapter 25 reference: freshness, backfill and erasure types

Companion to *Freshness, Generations, and Model Migration* (Chapter 25 of the second
edition). The chapter keeps the publish order, the generation lifecycle, the
Drift-Adapter protocol and the erasure stages; this page keeps the type-level
detail that moved out of it. Every listing is an excerpt of the file named in its
header.

## Provider-hosted files (Microsoft.Extensions.AI)

`IHostedFileClient` uploads files, `HostedFileContent` and
`HostedVectorStoreContent` refer to them, and `HostedFileSearchTool` asks a
supporting provider to run retrieval over a vector store it owns. In
Microsoft.Extensions.AI 10.11.1 (the pin in `Directory.Packages.props`),
`IHostedFileClient` carries the `[Experimental]` diagnostic `MEAI001`; the
content types and `HostedFileSearchTool` are not marked experimental.

## ReingestOutcome

`DocumentReingestService` returns a `ReingestOutcome`
(`src/SmartDocs.Ingestion/Events/DocumentReingestService.cs`). Two fields matter
for freshness:

- `PriorVersionKnown` is `false` when a volatile registry had no record of the
  document, so leftovers could not be identified.
- `ChangedTextChunkIds` lists ids that survive the re-ingest but whose text may
  have changed. Chunk ids are positional (`{DocumentId}#{ChunkIndex}`), so a
  surviving id keeps a citation resolvable without proving the text is the same.

## Erasure deadline policy

```csharp
// from src/SmartDocs.Operations/Compliance/ErasureDeadlinePolicy.cs
public ErasureDeadline Compute(DateTimeOffset receivedAt, ErasureExtension? extension)
{
    var due = receivedAt.AddMonths(1);

    // An extension counts only if the notice reached the subject within the
    // first month; a late notice does not move the deadline.
    if (extension is { } ext && ext.NoticeSentAt >= receivedAt && ext.NoticeSentAt <= due)
    {
        return new ErasureDeadline(receivedAt.AddMonths(3), Extended: true, ExtensionReason: ext.Reason);
    }
    return new ErasureDeadline(due, Extended: false);
}
```

`DateTimeOffset.AddMonths` clamps to the end of a shorter month, which is what a
request received on 31 January needs (due 28 February).

## Backfill options and report

```csharp
// from src/SmartDocs.Operations/BackfillScheduler.cs
public sealed record GenerationBackfillOptions(
    BackfillSchedule Schedule = BackfillSchedule.OffPeakNightlyBatch,
    int BatchSize = 100,
    int MaxRetries = 3);

public BackfillScheduler(DocumentPublicationService target, IDocumentRegistryReader? registry = null, Func<int, TimeSpan>? backoff = null)
// ...
```

The schedules are `OffPeakNightlyBatch`, `BackgroundTrickle` and
`ParallelShadowThenCutover`. The report counts each document as `Published`,
`Unchanged` (fingerprint already published, nothing embedded), `Rejected` by
validation, `Stale`, or `Skipped` (the progress cursor already had it).

- **Rate limits:** batch the calls (`BatchSize`), and for a large build reserve
  Azure OpenAI provisioned throughput so the job does not compete with live
  traffic.
- **Backoff:** a 429 or transient 5xx retries the whole batch with exponential
  backoff (`MaxRetries`). Re-embedding is a pure function of the chunk text, so
  retrying is always safe.
- **Checkpoint and resume:** `BackfillProgress` records what is done. A
  tombstoned document whose source file was not purged is republished on a
  resumed backfill, which is why erasure purges sources first.

## Known gaps that touch this chapter

The current list is `docs/production-readiness.md`. The four gaps recorded below
on 2026-11-25 are closed in code (`edition-2` @ `bcfe0d8`): the reindex job builds
pgvector generations (`--postgres`) and hybrid Qdrant generations, a store that
implements `IVectorStoreScroll` verifies a partial erasure over every matching
row, and the `postgres` invalidation bus carries evictions to other instances.
The Qdrant and PostgreSQL paths passed against local servers on 2026-11-26
([live-matrix-2026-11-26.md](../qualification/live-matrix-2026-11-26.md)). Azure
AI Search has never run and has no scroll here, so a partial erasure there can
end inconclusive.

## Known limits recorded on 2026-11-25

The chapter states these limits in one neutral sentence each. This is the
detail as of `edition-2` at `ef9092a`; update or remove an entry when the code
that closes it lands.

- **PostgreSQL generations.** `PostgresGenerationPointer` and a retriever that
  reads the pinned table name exist, but no `IGenerationIndexProvisioner`
  creates or drops a table per generation, so the reindex tool cannot build,
  publish or collect a pgvector generation. Create and drop the per-generation
  table yourself, or implement the provisioner.
- **Qdrant hybrid generations from the reindex tool.**
  `QdrantGenerationIndexProvisioner` has a hybrid mode, but
  `ReindexBackend.Select` constructs it without `QdrantHybridVectors`, and
  `IndexGenerationSpec` does not record the vector layout, so a generation the
  tool builds is single-vector. Build hybrid generations from code that
  registers `QdrantHybridVectors` (`AddSmartDocsQdrantGenerations`).
- **Cross-process cache eviction.** `CachedDependencyTracker` lives in one
  process, so a publish evicts only the entries the publishing process
  registered. The reindex job and a separate ingest host publish in their own
  process; the API instances' entries fall back to their TTL (still safe: the
  generation is in every partition key and every hit is reauthorized). Keep
  TTLs short, or broadcast publications (Redis pub/sub, Service Bus) to an
  `ICacheInvalidator` in every instance. The process-local `QueryCache` is not
  tracked, and no host composes it.
- **Partial-erasure verification.** `IVectorStore` has no cursor or offset, so
  the generation-aware store's `CountRemainingAsync` probes one page at a time
  by filter. A whole-document erasure always converges; for a partial erasure,
  unlisted rows that fill a full probe page can hide later rows. Confirm with
  the backend's own scroll or count API (Qdrant scroll, Azure AI Search
  `$count`) before signing a receipt for a partial erasure.
