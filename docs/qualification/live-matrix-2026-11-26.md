# Live qualification matrix, 2026-11-26

What ran against a real service on 2026-11-26, on the same developer machine as the
[2026-11-25 record](live-matrix-2026-11-25.md), after the author approved installing pgvector,
Neo4j and the ONNX reranker model. Every count below is from one full `dotnet test` run of that
day with every local gate open; nothing is carried over from an earlier record.

## Machine and versions

| Item | Value |
|---|---|
| OS | Windows 11 Pro 10.0.26200 |
| .NET SDK | 11.0.100 (picked by `global.json`); projects target `net10.0` |
| Source | branch `edition-2`, commit `d9169ca` plus the working tree that adds `PostgresVectorStoreConformanceTests` and the `RUN_ONNX_INTEGRATION` gate |
| Qdrant | 1.19.1 (`C:/Users/Dahir/Tools/qdrant/qdrant.exe`), started for the run on 127.0.0.1 with throw-away storage, stopped afterwards |
| PostgreSQL | 18.4 (`postgresql-x64-18` Windows service, port 5432), user `postgres`, with **pgvector 0.8.7** built from the official source tag `v0.8.7` with MSVC 14.52 (`nmake /F Makefile.win`, then `install`) |
| Neo4j | Community **2026.10.2** (zip from `dist.neo4j.org`, SHA-256 checked against the published `.sha256`) on a Temurin 21.0.13 JRE for the full run (Neo4j 2026.x supports Java 21 and 25); Bolt on `localhost:7687`; no plugins. Re-run the same day on a **Temurin 25.0.5.1** JRE, which replaced the 21 runtime on this machine: `Neo4jGraphTenantTraversalTests` 1/1 |
| Ollama | 0.40.18 at `localhost:11434` (`llama3.2`, `nomic-embed-text`) |
| ONNX reranker | `bge-reranker-v2-m3`: `model.onnx` + `model.onnx_data` (fp32, 2,271,088,656 bytes, SHA-256 matching the Hugging Face LFS id) from `onnx-community/bge-reranker-v2-m3-ONNX`, the ONNX conversion of `BAAI/bge-reranker-v2-m3`; `sentencepiece.bpe.model` from `BAAI/bge-reranker-v2-m3` |

## Command

```powershell
$env:RUN_QDRANT_INTEGRATION = "1"
$env:RUN_POSTGRES_INTEGRATION = "1"
$env:POSTGRES_CONNECTION_STRING = "Host=localhost;Port=5432;Username=postgres;Database=postgres"
$env:RUN_OLLAMA_INTEGRATION = "1"
$env:RUN_NEO4J_INTEGRATION = "1"
$env:NEO4J_URI = "bolt://localhost:7687"; $env:NEO4J_USER = "neo4j"; $env:NEO4J_PASSWORD = "<your password>"
$env:RUN_ONNX_INTEGRATION = "1"
$env:ONNX_RERANKER_DIR = "<folder with model.onnx, model.onnx_data and sentencepiece.bpe.model>"
dotnet test RAG-in-DotNet.slnx -c Release
```

## Result

**2,089 passed, 0 failed, 11 skipped** (Security 73; FailureLabs 30, 2 skipped; Eval 105;
Integration 167, 9 skipped; Unit 1,714).

| Gate | Result |
|---|---|
| Qdrant 1.19.1 | **16/16** |
| PostgreSQL 18.4 + pgvector 0.8.7 | **11/11**: pointer row CAS, LISTEN/NOTIFY invalidation bus, both hybrid-retriever tests, the reindex provisioner end to end (discover, build, validate, publish, pointer row moved), and the six storage-key conformance cases of the new `PostgresVectorStoreConformanceTests` |
| Neo4j 2026.10.2 | **1/1** (`Neo4jGraphTenantTraversalTests`: a tenant-scoped walk never crosses another tenant's node or edge) |
| Ollama 0.40.18 | **2/2** (embed, chat) |
| ONNX `bge-reranker-v2-m3` | **1/1** (`OnnxModelIntegrationTests`: the real cross-encoder ranks the relevant passage first) |
| Azure AI Search, Azure deployment | **not run: no Azure subscription** (9 tests skipped). The Azure legs stay *written and compiled, not qualified*. |
| Version-pair labs (`RUN_BUILD_LABS`) | not run (2 skipped): they restore packages from nuget.org; last recorded pass at the 2026-11-20 freeze ([maf-1.28.md](maf-1.28.md)) |

Each run removed what it created: no `sd_*` or `smartdocs*` test table was left in the
`postgres` database. The `vector` extension stays created in that database.

## What this does and does not show

It shows that every local backend adapter in the repository (Qdrant, pgvector, Neo4j), the
reindex job's Qdrant and PostgreSQL generations, the PostgreSQL invalidation bus, the Ollama
provider and the ONNX reranker work against real local servers and model files on this date. It
does not show capacity, latency under load, managed services (Azure Database for PostgreSQL,
Neo4j AuraDB), any Azure service, or answer quality (levels 3 and 5 in
[production-readiness.md](../production-readiness.md)).
