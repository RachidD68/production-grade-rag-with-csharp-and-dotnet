# ReliableIngestion — one lifecycle, two scopes (Chapters 5 and 25)

```bash
dotnet run --project samples/ReliableIngestion                         # temporary folder, deleted after the run
dotnet run --project samples/ReliableIngestion -- --dir ingestion-state  # an empty or new folder, kept
```

## Part 1 — the document scope (Chapter 5)

Inside one generation, `DocumentPublicationService` runs **prepare → validate →
publish → collect** against a durable `FileDocumentRegistry` (JSON Lines journal plus
snapshot, one writer, lock-free readers):

- three documents are published; each version is a `RevisionFingerprint`
  (`sha-…`) of the content, the parser and the ACL stamps;
- the same bytes under a newer sequence are a **no-op** (nothing is embedded);
- the handbook shrinks from four chunks to two: the new version supersedes the old,
  `CollectAsync` deletes nothing inside the 5-minute grace period and the four old
  rows after it, so no orphan survives;
- a late event (sequence 2 after 3) is refused with `StaleRevisionException`;
- a second writer on the folder is refused; a `FileDocumentRegistryReader` reads
  while the writer holds the lock; the registry reopened from disk has the same
  record.

## Part 2 — the generation scope (Chapter 25)

`IndexGenerationLifecycle` over `FileIndexGenerationRegistry`,
`FileActiveGenerationPointer` and `FileErasureTombstoneLog`:

- generation 1 is validated and published (pointer: unset → g1);
- generation 2 is rebuilt; a publisher that still expects an unset pointer loses
  the compare-and-swap (`PublishConflictException`) and the pointer does not move;
  the real publish moves it to g2 and retires g1;
- a GDPR erasure is applied to the active generation **only**. The retired g1
  still holds the text, which is what `IErasureTombstoneLog` is for;
- the rollback to g1 re-applies the tombstone **before** the pointer moves, so the
  erased text never serves again;
- collect refuses the active generation and a retired one inside its 24 h
  retention, then collects g2 and drops its physical index.

The registries, the pointer and the erasure log are files; the vector stores are in
memory, so the "restart" reopens the registry only. The clock (`SampleClock`) is
moved by hand. The erasure step is written out in the sample; the erasure store that
covers every generation at once is `GenerationAwareErasureStore` (Chapter 27).

Observed output (versions are content hashes, so they are stable):

```
handbook seq 1: prepare (4 chunk(s)) -> validate -> publish sha-ade95a40baf0146d
handbook seq 2 (same bytes): prepare -> IsNoOp=True (fingerprint sha-ade95a40baf0146d is already published; nothing embedded)
handbook seq 3: prepare (2 chunk(s)) -> validate -> publish sha-5b57c22d82f545c5 (supersedes sha-ade95a40baf0146d, 4 rows to collect)
collect at once: 0 row(s) deleted (the grace period of 5 min protects in-flight requests)
collect 6 min later: 4 row(s) deleted: contoso/handbook#0@sha-ade95a40baf0146d, ...
a publisher that still expects an unset pointer: refused (Cannot make 'g-20261119-002' active: expected the pointer at '(unset)', found 'g-20261119-001'.)
erasure of review-e123 (tombstone #1): 0 row(s) left in g-20261119-002, but 1 row(s) still in retired g-20261119-001
rollback to g-20261119-001: erasures re-applied first (watermark 1); pointer -> g-20261119-001; review-e123 rows in g-20261119-001: 0
history of g-20261119-002: Discovered -> Preparing -> Validating -> Ready -> Published -> Retired -> Collected
```
