# Live qualification matrix, 2026-11-25

What ran against a real service on 2026-11-25, on one developer machine, and what did not.
Every count below is from a test run of that day; nothing is carried over from an earlier
record. A gate that did not run is listed with the reason, and stays *written and compiled,
not qualified* in [production-readiness.md](../production-readiness.md).

## Machine and versions

| Item | Value |
|---|---|
| OS | Windows 11 Pro 10.0.26200 |
| .NET SDK | 11.0.100 (picked by `global.json` 10.0.100, `rollForward: latestMajor`); projects target `net10.0` |
| Source | branch `edition-2`, commit `ef9092a` plus the uncommitted working tree of 2026-11-25 (the production-gap changes recorded in production-readiness.md) |
| Qdrant | 1.19.1 (`C:/Users/Dahir/Tools/qdrant/qdrant.exe`, commit `6ab21cac`), started for the run with storage in `C:/Temp/sdqd1125`, stopped by its PID afterwards |
| PostgreSQL | 18.4 (`postgresql-x64-18` Windows service, port 5432), user `postgres`; **no `vector` extension available** (`pg_available_extensions` has no `vector` row) |
| Ollama | 0.40.18 at `localhost:11434`; models present: `llama3.2` (3.2B Q4_K_M), `llama3.1:8b` (Q4_K_M), `nomic-embed-text` (F16), tags `smartdocs-eval-gen`, `smartdocs-eval-judge` |
| Packages | Qdrant.Client 1.20.0, Npgsql 10.0.3 (central pins in `Directory.Packages.props`) |

## Matrix

| Gate | Command (from the repo root) | Result |
|---|---|---|
| Qdrant (`Category=RealQdrant`) | `RUN_QDRANT_INTEGRATION=1 QDRANT_ENDPOINT=localhost:6334 dotnet test tests/SmartDocs.IntegrationTests -c Release --filter "Category=RealQdrant"` | **16 passed, 0 failed, 0 skipped** |
| Qdrant, every test whose name matches `Qdrant` | `RUN_QDRANT_INTEGRATION=1 QDRANT_ENDPOINT=localhost:6334 dotnet test RAG-in-DotNet.slnx -c Release --filter "FullyQualifiedName~Qdrant"` | **104 passed, 0 failed** (unit 77, integration 27) |
| PostgreSQL (`Category=RealPostgres`) | `RUN_POSTGRES_INTEGRATION=1 POSTGRES_CONNECTION_STRING="Host=localhost;Port=5432;Username=postgres;Database=postgres" dotnet test tests/SmartDocs.IntegrationTests -c Release --filter "Category=RealPostgres"` | **2 passed, 3 failed** (the three need `pgvector`, see below) |
| Ollama (`Category=RealOllama`) | `RUN_OLLAMA_INTEGRATION=1 dotnet test tests/SmartDocs.IntegrationTests -c Release --filter "Category=RealOllama"` | **2 passed, 0 failed** (embed 7 s, chat 41 s) |
| ONNX real-model reranker | `OnnxModelIntegrationTests.Scores_documents_with_real_model` | **not run: model not present** (no `bge-reranker-v2-m3/model.onnx` or `sentencepiece.bpe.model` on disk; the test also carries a hard `Skip`). No download was made. |
| Neo4j (`RUN_NEO4J_INTEGRATION`) | | **not run: Neo4j is not installed** on this machine (no service, no binary) |
| Azure AI Search (`RUN_AZURE_SEARCH_INTEGRATION`) | | **not run: no Azure subscription**; Azure qualification is postponed by the author until one exists |
| Azure deployment (`deploy-prod.yml`, smoke test) | | **not run**, same reason |
| Version-pair labs (`RUN_BUILD_LABS`) | | not run on 2026-11-25 (last recorded pass: the 2026-11-20 freeze, [maf-1.28.md](maf-1.28.md)) |

The connection string carries no password: the local server accepted the connection for user
`postgres` without one being supplied by the test (psql connected the same way with `-w`).

### Qdrant, test by test (16)

All passed: the vector-store round trip; the six conformance tests (stamps round trip, delete
by storage key, delete by chunk id leaves stamped rows, two tenants with one document id, two
versions of one chunk, tenant pre-filter draws top K); `ExistsAsync` before and after create
and drop; the generation tests (pointer CAS, racing alias writer, drop of a missing
collection, ensure on the alias name, integral regions and numeric tenant stamp, hybrid
generation served by the Qdrant hybrid retriever); the reindex CLI end to end, which now also
asserts that the job's generation is `qdrant/hybrid/v1` with a 256-wide named `dense` vector
and an IDF `sparse` vector and that `QdrantHybridRetriever` answers from it; and the new
scroll test (301 points across Qdrant's 256-point scroll page, a partial erasure that finds
and removes the subject's row hidden behind a full probe page, 300 points left).

### PostgreSQL, test by test (5)

| Test | Outcome |
|---|---|
| `PostgresGenerationPointerTests.Row_swap_succeeds_once_and_fails_on_a_stale_expected_revision` | passed |
| `PostgresCacheInvalidationBusTests.A_publication_in_one_instance_evicts_the_entry_another_instance_stored` (LISTEN/NOTIFY across two connections, then a generation move from a third) | passed |
| `PostgresHybridRetrieverTests.Fused_results_keep_each_rows_stamps_when_tenants_share_a_chunk_id` | failed: `0A000: extension "vector" is not available` |
| `PostgresHybridRetrieverTests.A_scoped_query_returns_only_the_callers_row_of_a_shared_chunk_id` | failed: same |
| `PostgresGenerationProvisionerIntegrationTests.Discover_build_validate_and_publish_write_a_pgvector_generation_and_move_the_pointer_row` | failed: same, at the build's `CREATE EXTENSION IF NOT EXISTS vector` |

The three failures are an environment gap, not a code result: this PostgreSQL 18 install has no
`pgvector` extension files, and nothing was installed for the run. The pgvector provisioner,
its table DDL and the hybrid retriever are therefore **not qualified** against a live server;
the pointer row and the cache-invalidation bus are. Each run removed what it created (the
throw-away pointer and generation tables, and the default pointer table when the run had
created it).

## What this does and does not show

It shows that the Qdrant adapters, the reindex job's hybrid Qdrant generation, the
PostgreSQL pointer row, the PostgreSQL LISTEN/NOTIFY invalidation bus and the Ollama provider
work against those local servers on this date. It does not show anything about capacity,
latency under load, Qdrant 1.20 servers, a managed PostgreSQL, Azure services, or answer
quality (levels 3 and 5 in [production-readiness.md](../production-readiness.md)).
