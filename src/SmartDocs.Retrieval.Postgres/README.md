# SmartDocs.Retrieval.Postgres

Postgres + pgvector hybrid retriever for the **SmartDocs** RAG stack — the companion
library to *Production-Grade RAG with C# and .NET*.

Provides `PostgresHybridRetriever`, which runs dense ranking, full-text ranking, and
Reciprocal Rank Fusion inside a single SQL round-trip over Npgsql — the "the database
is the hybrid" pattern. Install this package to use Postgres as your hybrid store; it
brings the `SmartDocs.Retrieval` engine with it.

Also provides `PostgresGenerationPointer`: the active index generation as one row of
`smartdocs_active_generation`, moved with a compare-and-swap on its revision. A request
pinned to a generation reads that generation's table.

## Row keys and versions

The fused ranking is joined back to the table on `PostgresHybridOptions.RowKeyColumn`,
which defaults to the chunk-id column. The request's tenant filter keeps tenants apart,
but if one table holds several versions of the same chunk id in the same tenant, the
default join returns that chunk once per version. Give such a table a unique row-key
column (the `StorageKey.ToPointKey()` value) and set `RowKeyColumn` to it.

## Install

```bash
dotnet add package SmartDocs.Retrieval.Postgres
```

## License

MIT © Rachid Dahir
