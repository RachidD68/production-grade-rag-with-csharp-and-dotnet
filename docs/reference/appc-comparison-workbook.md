# Appendix C reference: the backend comparison workbook

*Moved from Appendix C (Backend Comparison Workbook) of the second edition, November 2026.*
The appendix keeps the backend map, the decision rules, the decision-record skeleton and one
dated measurement; this page keeps the field tables you copy into your own repository.

One record per candidate profile. A profile is a backend plus everything that changes its
behavior: version, tier or hardware, index parameters, quantization, analyzer and filter schema.
Two Qdrant collections with different HNSW settings are two profiles. Add a value column next
to each table and leave a cell as "not measured" until an experiment fills it.

## Retrieval contract

| Field | Unit | How to obtain it |
|---|---|---|
| Dense path | yes / no | Adapter type, embedding model, dimensions and metric fixed at collection creation. |
| Lexical path | yes / no | Where the lexical leg runs (service, SQL, in process) and the analyzer it uses. |
| Hybrid fusion | where | Server-side in one call, or in .NET through `HybridRetriever`. Name the fusion method. |
| Candidate limits | count | Maximum top-k, prefetch size and any page limit the service imposes. |
| Score meaning | text | What the returned score is (cosine, RRF rank score, BM25) and whether it is comparable across queries. |
| Recall@k vs exact | ratio | The approximate store's top-k scored against `InMemoryVectorStore` on the same vectors. |

## Filters and authorization

| Field | Unit | How to obtain it |
|---|---|---|
| Tenant pre-filter | pass / fail | The conformance case that asks for the top-k of one tenant while another tenant's rows sit closer to the query. |
| Storage-key cases | pass / fail | Two versions of a chunk, two tenants with the same document id, delete by key, delete by chunk id, stamp round-trip. |
| Filter before ranking | yes / no | Whether the predicate restricts the candidate set or trims results afterwards. |
| Unsupported filter | behavior | Fails closed with an error, or silently widens. Only the first is acceptable. |
| Extra checks needed | text | Any separate index or second authorization pass the backend forces on you. |

The storage-key and tenant cases are the shared suite in
`tests/SmartDocs.TestSupport/VectorStoreConformance.cs`.

## Publication and consistency

| Field | Unit | How to obtain it |
|---|---|---|
| Update visibility | seconds | Time from upsert returning to the row appearing in search. Zero for InMemory; measure the others. |
| Delete visibility | seconds | Same measurement for a delete, which is the one an erasure request depends on. |
| Batch atomicity | yes / no | Whether a failed batch can leave half its rows visible. |
| Generation switch | mechanism | Alias, pointer table or index name the reader pins at request start. |
| Interrupted build | behavior | What readers see when an index build dies halfway, and how you resume or discard it. |

Measure these under churn: run a source update and an access revocation while queries are in
flight, and check which version each query returned.

## Operations and recovery

| Field | Unit | How to obtain it |
|---|---|---|
| Query latency | ms p50/p95 | After a stated warm-up, at a stated concurrency, with the query count printed next to the percentile. |
| Throughput | queries/s | At the concurrency you expect in production, with the error rate at that load. |
| Index build time | minutes | Full corpus from embedded chunks, batch size stated. |
| Memory and disk | GB | Total footprint including index and payload, not raw vector bytes. |
| Backup and restore | seconds | A real snapshot and a real restore, with the restored row count checked against the source. |
| Supported storage | text | The storage the vendor supports for this topology, and whether your deployment uses it. |

## Migration paths

The index is derived data and the source documents stay the system of record, so a move between
backends is a rebuild behind the same `IRetriever`/`IVectorStore` ports:

- InMemory to any persistent store: re-run ingestion, or replay the embedded chunks through
  `UpsertAsync` on the new store.
- Postgres to Qdrant: the common move when one instance stops keeping up. Read rows in batches,
  upsert into a fresh collection, then cut over.
- Qdrant to Azure AI Search: rare, usually driven by vendor consolidation rather than scale.
- Any store to InMemory: for evals only.

Run the cutover as a generation switch with validation and rollback (the freshness chapter),
not as a one-off copy script.
