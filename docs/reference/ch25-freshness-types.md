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

These are summarized here and recorded in full in `docs/production-readiness.md`:

- No pgvector generation provisioner (ADR-0021): the reindex job cannot build,
  publish or collect a pgvector generation.
- Incomplete Qdrant hybrid provisioning in the reindex tool:
  `ReindexBackend.Select` constructs `QdrantGenerationIndexProvisioner` without
  `QdrantHybridVectors`, so job-built generations are single-vector.
- Cursorless erasure verification: `IVectorStore` has no cursor, so partial
  erasures are verified one probe page at a time.
- No cross-process cache eviction: a publish evicts dependent cache entries only
  in the publishing process.
