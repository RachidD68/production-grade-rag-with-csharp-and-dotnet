# SmartDocs.Ingestion

Document ingestion for the **SmartDocs** RAG stack — the companion library to
*Production-Grade RAG with C# and .NET*.

Turns raw documents into embedded chunks ready for indexing: document loaders,
chunkers (recursive, semantic, code-aware via Roslyn, PDF via PdfPig), and the
embedding pipeline that attaches vectors and metadata.

## Install

```bash
dotnet add package SmartDocs.Ingestion
```

## Re-ingesting documents for several tenants

`DocumentReingestService` re-chunks a changed document, publishes the new version through
the document registry and collects the superseded rows. The `rechunk` delegate passed to
its constructor is not told the tenant, so on its own the service serves only
`DocumentReingestOptions.DefaultTenantId` and refuses an event for any other tenant: a
re-chunk that does not know the tenant could return another tenant's source.

Set `DocumentReingestOptions.RechunkForTenant` to ingest every tenant's events. It receives
`(tenantId, documentId, cancellationToken)` and returns that tenant's current chunks. When
it is set it is used for every call, the default tenant included, and the constructor's
`rechunk` is not called.

```csharp
var reingest = new DocumentReingestService(
    rechunk: (documentId, ct) => throw new InvalidOperationException("RechunkForTenant serves every tenant."),
    embedder, store, registry,
    new DocumentReingestOptions
    {
        IndexGeneration = "gen-0",
        RechunkForTenant = (tenantId, documentId, ct) => LoadAndChunkAsync(tenantId, documentId, ct),
        Logger = loggerFactory.CreateLogger<DocumentReingestService>(),
    });
```

Set `DocumentReingestOptions.Logger` to receive the publication warnings. The one to watch
is `superseded-by-rechunk`: a redelivered event was re-chunked to another version (after a
chunker change, say), so its pending revision was rejected and the new version published in
its place. Left `null` (the default), the warnings are discarded.

## Reading erasure tombstones from another process

`FileErasureTombstoneLog.OpenAsync` opens the durable tombstone log as its single writer and
holds `tombstones.lock`. Another process (the generation lifecycle, or the erasure store in
the API) reads the same directory without the lock through
`FileErasureTombstoneLog.ReadFromDirectoryAsync(directory, afterSequence)`: it returns every
tombstone with a sequence above `afterSequence`, in order, as of the call. A compaction
running at the same time is tolerated, an append still in flight is ignored, and a missing
directory or log reads as empty.

```csharp
await foreach (var tombstone in FileErasureTombstoneLog.ReadFromDirectoryAsync(tombstoneDirectory, afterSequence: watermark, ct))
{
    // apply the erasure; tombstone.Sequence becomes the new watermark
}
```

## License

MIT © Rachid Dahir
