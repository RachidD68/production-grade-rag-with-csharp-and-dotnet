# Appendix A: reader-code listings for the worked solutions

*Moved from Appendix A of the second edition, November 2026.* These are reader code, not part of
the companion repository: model solutions to chapter exercises, written against the repository's
real types. Appendix A gives the steps and the expected results; this file keeps the longer
listings it points to. Check each signature against the current source before compiling.

## Choosing RAG: full context versus retrieval at five documents

A method beside `AskAsync` in `samples/HelloWorldRag/HelloWorldRag.cs` that builds the same prompt
over every document and reports input tokens and elapsed time.

```csharp
// Reader code: an exercise solution, not part of the companion repository
public static async Task<(string Text, long? InputTokens, TimeSpan Elapsed)> AskWithFullContextAsync(
    IChatClient chat, IReadOnlyList<string> documents, string question,
    CancellationToken cancellationToken = default)
{
    // ... argument guards
    var contextBlock = string.Join(Environment.NewLine,
        documents.Select((d, i) => $"[Source {i + 1}] {d}"));
    // ... same prompt as AskAsync, over contextBlock

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var response = await chat.GetResponseAsync(prompt, cancellationToken: cancellationToken);
    sw.Stop();
    return (response.Text ?? string.Empty, response.Usage?.InputTokenCount, sw.Elapsed);
}
```

## Indexing: a last-sentence strategy

Start from `SubChunkIndexingStrategy` in `src/SmartDocs.Ingestion/Indexing/Strategies.cs`, take the
last sentence instead of the first, and pass `Strategy` to `IndexedRepresentation.For`.

```csharp
// Reader code: an exercise solution, not part of the companion repository
public sealed partial class LastSentenceIndexingStrategy : IIndexingStrategy
{
    public string Strategy => "last-sentence";
    // ... SentenceSplit() regex as in SubChunkIndexingStrategy

    public async IAsyncEnumerable<IndexedItem> IndexAsync(
        DocumentChunk chunk,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // ... argument guard and await Task.Yield()
        var parts = SentenceSplit().Split(chunk.Text);
        var last = parts.LastOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
        if (string.IsNullOrEmpty(last)) yield break;
        yield return new IndexedItem(last, IndexedRepresentation.For(chunk, Strategy, 0));
    }
}
```

## Vector indexes: a pgvector adapter, in detail

- Table: `point_key text primary key` (`StorageKey.ToPointKey()`), `chunk_id`, `document_id`,
  `chunk_index`, `text`, offsets, metadata columns, `tenant_id`, `access_group`,
  `document_version`, nullable `index_generation`, `locator jsonb` and `embedding vector(n)`.
- `EnsureCollectionExistsAsync` creates the extension, the table, an HNSW index
  (`embedding vector_cosine_ops`) `WITH (m = 16, ef_construction = 128)` and btree indexes on
  `tenant_id` and `access_group`. `UpsertAsync` batches `INSERT ... ON CONFLICT (point_key) DO UPDATE`.
- `SearchAsync` runs `SET LOCAL hnsw.ef_search = @ef` and `SET LOCAL hnsw.iterative_scan = relaxed_order`
  in a transaction, then `SELECT ..., 1 - (embedding <=> @q) AS score FROM t WHERE <compiled MetadataFilter>
  ORDER BY embedding <=> @q LIMIT @k`, a pre-filter inside the index scan.
- `DeleteAsync` deletes `WHERE chunk_id = ANY(@ids) AND tenant_id IS NULL AND document_version IS NULL`;
  `DeleteByStorageKeyAsync` deletes `WHERE point_key = ANY(@keys)`.
- The fixture derives from `VectorStoreConformance`, uses a uniquely named table per case, drops it in
  `DisposeStoreAsync`, and is gated with `RequiresEnvFact` on `RUN_POSTGRES_INTEGRATION`.

## Capstone: LocalReference settings

The settings that clear the first refused `LocalReference` start (see also `docs/compositions.md`):

- `SmartDocs__Llm__Provider=Ollama`
- `SmartDocs__Retrieval__Backend=qdrant`, with `SmartDocs__Retrieval__Qdrant__Host=localhost` and
  `SmartDocs__Retrieval__Qdrant__Collection=smartdocs`
- `SmartDocs__Registry__Directory=./.smartdocs-reindex/registry` and
  `SmartDocs__Generations__Directory=./.smartdocs-reindex/generations`, the folders the reindex job
  writes with `--state`
- `SmartDocs__Generations__Pointer=qdrant-alias`, matching the reindex tool's `--alias`
- `SmartDocs__Authorization__EntitlementsFile` pointing at an existing `entitlements.json`, such as
  `{"contoso":{"alice":{"clearance":"Internal","groups":["finance"],"disabled":false}}}`
- `SmartDocs__Authentication__Audience=smartdocs-local` and a `SmartDocs__Authentication__SigningKey`
  of at least 32 bytes in user-secrets
