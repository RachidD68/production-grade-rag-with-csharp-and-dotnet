# Chapter 4 reference: EmbeddingService and EmbeddingCache internals

Companion to *Embeddings and Retrieval Benchmarks* (second edition, Chapter 4).
The chapter keeps the decision (one prompt scheme per model, the model name on
every vector, a cache keyed on the model) and the one-call `EmbedAsync` path.
This page holds the lower-level detail it points to.

## The streaming overload

`EmbeddingService` has a second `EmbedAsync` overload for ingestion. It buffers
the incoming chunks into groups of `BatchSize` (default
`EmbeddingService.DefaultBatchSize = 64`) and sends each group in one provider
call. The final partial batch is flushed the same way.

```csharp
// from src/SmartDocs.Ingestion/Embeddings/EmbeddingService.cs
public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
    IAsyncEnumerable<DocumentChunk> chunks,
    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
{
    // ... argument guard
    var batch = new List<DocumentChunk>(BatchSize);
    await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
    {
        ArgumentNullException.ThrowIfNull(chunk);
        batch.Add(chunk);
        if (batch.Count < BatchSize)
        {
            continue;
        }

        foreach (var embedded in await EmbedBatchAsync(batch, cancellationToken).ConfigureAwait(false))
        {
            yield return embedded;
        }

        batch.Clear();
    }
    // ... flush the final partial batch the same way
}
```

The streaming overload keeps one batch in flight at a time. For concurrency
and retry on 429 responses, use `BatchEmbeddingPipeline` (shown in the chapter).

## The vector-count guard

Inside `EmbedBatchAsync`, the service checks that the provider returned exactly
one vector per input and throws `InvalidOperationException` otherwise. Without
the check, a provider that drops one input from a batch shifts every later
vector onto the wrong chunk, and nothing else in the pipeline notices.

## Empty chunks

`EmbedQueryAsync` guards against a blank query (a blank query is a caller bug).
`EmbedAsync(DocumentChunk)` does not guard against an empty or whitespace-only
chunk, because the chunkers of Chapter 6 never emit empty chunks. If you write
your own chunker, drop empty chunks upstream rather than embed them.

## EmbeddingCache key details

`EmbeddingCache` (`src/SmartDocs.Performance/EmbeddingCache.cs`) is a decorator
over any `IEmbeddingGenerator<string, Embedding<float>>`. Its key is
`"emb:v2:" + CacheKeys.Digest(provider, modelId, dimensions, text)`.

- The default `modelId` and `dimensions` come from the inner generator's
  `EmbeddingGeneratorMetadata`. A per-request `EmbeddingGenerationOptions.ModelId`
  or `Dimensions` overrides them.
- When the inner generator reports no model id, the cache falls back to a
  per-instance id (`"instance-" + Guid`), so two unnamed generators never share
  entries.
- A request whose options carry a `RawRepresentationFactory` or a non-empty
  `AdditionalProperties` bypasses the cache, because provider-specific options
  can change the vector in ways the key does not see.

## BatchEmbeddingPipeline dispatch loop

*Added 2026-11-25; moved here from the chapter, which keeps the retry policy.*

`BatchEmbeddingPipeline.EmbedAsync` buffers the incoming stream into
fixed-size batches (default 32), then dispatches them with at most
`MaxConcurrency` (default 4) provider calls in flight. Results land in an
index-keyed array, so output order matches input order whatever order the
calls complete in.

```csharp
// from src/SmartDocs.Ingestion/Embeddings/BatchEmbeddingPipeline.cs
public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
    IAsyncEnumerable<DocumentChunk> chunks,
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
{
    // ... buffer the stream into fixed-size batches, preserving order
    var maxConcurrency = Math.Max(1, _options.MaxConcurrency);
    using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    var results = new EmbeddedChunk[batches.Count][];
    var tasks = new Task[batches.Count];
    async Task EmbedBatchUnderGate(int idx)
    {
        try
        {
            results[idx] = await EmbedBatchAsync(batches[idx], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    for (int i = 0; i < batches.Count; i++)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        tasks[i] = EmbedBatchUnderGate(i);
    }

    await Task.WhenAll(tasks).ConfigureAwait(false);
    // ... yield results in batch order
}
```

Because the whole stream is buffered before the first call, memory grows with
the size of the load. Feed the pipeline one document set at a time.
