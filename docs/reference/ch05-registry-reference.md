# Chapter 5 reference: document contract and registry details

Companion to *Document Contracts and Reliable Ingestion* (second edition,
Chapter 5). The chapter teaches the identities, the registry record and the
prepare, validate, publish and collect lifecycle. This page holds the
lower-level details it points to.

## ContentHash

`ContentHash.Sha256Hex(text)` (`src/SmartDocs.Core/Documents/ContentHash.cs`)
returns the lower-case hex SHA-256 of the UTF-8 bytes of `text`. Every place
that pins evidence to bytes delegates to it, so ingestion hashes and citation
hashes never disagree about encoding.

## StorageKey: display form versus point key

`StorageKey.ToString()` is for people, not for parsing. Tenant `a` with chunk
`b/c` and tenant `a/b` with chunk `c` both print `a/b/c`. Equality and
`ToPointKey()` compare the three components separately, so never round-trip a
`StorageKey` through its string form.

## FileDocumentRegistry layout

`FileDocumentRegistry` (`src/SmartDocs.Ingestion/Registry/FileDocumentRegistry.cs`)
keeps one directory:

| File | Constant | Role |
|---|---|---|
| `journal.jsonl` | `JournalFileName` | One JSON line per write, flushed with `FileStream.Flush(flushToDisk: true)` before the write returns. |
| `snapshot.json` | `SnapshotFileName` | Every record as of a journal sequence; the journal is compacted into it every `CompactEvery` (1024) writes. |
| `registry.lock` | `LockFileName` | Held with `FileShare.None` for the writer's lifetime. |

```csharp
// from src/SmartDocs.Ingestion/Registry/FileDocumentRegistry.cs
public sealed class FileDocumentRegistry : IDocumentRegistry, IAsyncDisposable
{
    public const string JournalFileName = "journal.jsonl";
    public const string SnapshotFileName = "snapshot.json";
    public const string LockFileName = "registry.lock";
    public const int CompactEvery = 1024;

    private readonly Lock _lock = new();
    // ...
    public static Task<FileDocumentRegistry> OpenWriterAsync(
        string directory,
        TimeProvider? time = null,
        CancellationToken cancellationToken = default) =>
        OpenWriterAsync(directory, NullLogger.Instance, time, cancellationToken);
}
```

- Opening replays the snapshot, then each journal line past it exactly once. A
  torn final line is dropped and logged as a warning (use the
  `OpenWriterAsync` overload that takes an `ILogger` to see it).
- In-process concurrency uses the `System.Threading.Lock` type.
- `FileDocumentRegistryReader` takes no lock. It reads with shared access and
  reloads when a `FileSystemWatcher` reports a change or when the reload
  interval (default 2 s, `DefaultReloadInterval`) has passed, so reads are at
  most one interval stale.

## Registry durability

Every registry reports a `RegistryDurability`. `InMemoryDocumentRegistry`
(`src/SmartDocs.Core/Registry/InMemoryDocumentRegistry.cs`) implements the
same rules for tests and offline composition but reports `Volatile`: a restart
forgets every record. `DocumentReingestService` reads the flag to report
honestly whether it knew a document's prior version (a durable registry, or a
record that exists).

## DocumentReingestService and non-default tenants

The legacy re-chunk delegate takes only a document id. An event for a
non-default tenant is therefore refused unless you supply
`DocumentReingestOptions.RechunkForTenant`: a re-chunk that is not told the
tenant could return another tenant's text.

## Generation states

The generation scope of the lifecycle (Chapter 5's figure, owned in full by the
freshness chapter) uses its own state enum:

```csharp
// from src/SmartDocs.Core/Generations/IndexGeneration.cs
public enum IndexGenerationState
{
    Discovered,
    Preparing,
    Validating,
    Ready,
    Published,
    Retired,
    Collected,
    Failed,
}
```

The `ReliableIngestion` sample prints one generation's full history:
`Discovered -> Preparing -> Validating -> Ready -> Published -> Retired -> Collected`.

## Writing your own IDocumentRegistry

For a fleet of workers, implement `IDocumentRegistry` over a database whose
conditional update you have verified (in PostgreSQL, an
`UPDATE ... WHERE revision = @expected` that must affect exactly one row, with
the sequence comparison in the same statement). Two details:

- Override `RecordRechunkedAsync`. Its default interface body throws
  `NotSupportedException`. `DocumentPublicationService` deletes the re-chunked
  rows it had upserted before rethrowing, so a registry that skips the override
  fails loudly on a re-chunked redelivery but leaves no orphan rows.
- Run it through the same rules as the file registry's
  `Writes_follow_the_in_memory_registry_rules` test before you trust it.

## Redelivery of a pending revision that now chunks differently

When a redelivered event finds its own sequence still pending and the document
now chunks to a different version, `DocumentReingestService` replaces the
pending revision and logs a warning to `DocumentReingestOptions.Logger`. The
default is a null logger, which discards the warning; pass a real logger if you
want to see re-chunks in production.
