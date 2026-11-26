# Local setup (native install, no Docker)

Everything in this repo runs against services you install **natively on your
machine** — no Docker, no containers, no Azure subscription required to get
started. This guide lists what to install, in what order, and which chapters
actually need each service.

The golden rule: **start only what the chapter you're reading needs.** The
default app and every test run against an in-memory vector store, so for most of
the book the single required install is **Ollama**.

> Windows is the reference platform (PowerShell commands below). macOS/Linux
> equivalents are noted where they differ; the ports and connection strings are
> identical.

---

## What each service is for

| Service | Default port(s) | Required? | Used by |
|---|---|---|---|
| **.NET SDK** 10 or later | — | **Yes** | everything (projects target `net10.0`) |
| **Ollama** | 11434 | **Yes** (default LLM + embeddings) | `HelloWorldRag` (Chapter 1), `EmbeddingBenchmarks` (Chapter 4), the `LocalReference` composition (Chapter 29) + every sample's default provider |
| **PostgreSQL + pgvector** (pgvector 0.8.7+) | 5432 | Optional (recommended persistent store) | Chapter 8 storage decisions, Chapter 17 hybrid backends (`PostgresHybridRetriever`) |
| **Qdrant** 1.20.x | 6333 (REST), 6334 (gRPC) | Optional (alternate vector store) | `VectorDbComparison` (Chapter 8), the Qdrant hybrid retriever (Chapter 17), the reindex tool's `--qdrant` backend (Chapter 25), `LocalReference` (Chapter 29) |
| **Neo4j** 5.26 LTS | 7474 (HTTP), 7687 (Bolt) | Optional (graph chapters) | Chapters 16 and 20 (`Neo4jGraphStore`; `LazyGraphRagDemo` itself runs on an in-memory graph) |
| **Redis** | 6379 | Optional (distributed cache) | Chapter 24, the `AzureReference` cache (Chapter 29) |

**By default nothing but Ollama is needed.** The API (`SmartDocs.Api`), the
Hello-World sample, and the whole test suite use the built-in
`InMemoryVectorStore` and an in-memory cache. Persistent stores (Postgres,
Qdrant, Neo4j, Redis) are opt-in — a chapter wires one only when it supplies a
connection string via `UseQdrant(...)`, `UseNeo4j(...)`, `EnableCaching(...)`, or
`HybridRetrieverOptions.PostgresConnectionString`.

---

## 1. .NET SDK (required)

Install the .NET 10 SDK or later from <https://dot.net> (or
`winget install Microsoft.DotNet.SDK.10`). The SDK is the compiler and build
tooling; the projects target `net10.0` and pin `LangVersion` to 14, so a newer
SDK still builds C# 14 for .NET 10. `global.json` rolls forward to the newest
installed SDK (the second edition is built with SDK 11.0.100). Verify:

```powershell
dotnet --version   # 10.0.x or later
```

Then, from the repo root:

```powershell
dotnet restore
dotnet build
```

---

## 2. Ollama (required — local LLM + embeddings)

Ollama is the default provider (see [ADR-0008](decisions/0008-default-provider-ollama.md)):
no API key, no cloud, no spend.

1. Download and run the installer from <https://ollama.com/download> —
   `OllamaSetup.exe` on Windows (`brew install ollama` on macOS,
   `curl -fsSL https://ollama.com/install.sh | sh` on Linux). It installs a
   background service that listens on **http://localhost:11434**.
2. Pull the two models the book uses by default:

   ```powershell
   ollama pull nomic-embed-text   # 768-dim embeddings (~270 MB)
   ollama pull llama3.2           # chat model (~2 GB)
   ```

3. Verify:

   ```powershell
   ollama list                                   # both models listed
   curl http://localhost:11434/api/tags          # JSON with the two models
   ```

That's enough to run the API and the Hello-World sample end to end.

> **Switching to Azure OpenAI** is a config-only change (no install) — see
> [ADR-0008](decisions/0008-default-provider-ollama.md) for the
> `SmartDocs:Llm:Provider = AzureOpenAI` settings.

---

## 3. PostgreSQL + pgvector (optional — recommended persistent vector store)

Used by the Chapter 17 hybrid retriever (`PostgresHybridRetriever`, dense pgvector +
sparse `tsvector` fused with RRF in SQL). This is the recommended store when you
want persistence without a cloud account.

1. **PostgreSQL 16/17** — install the EDB Windows installer from
   <https://www.postgresql.org/download/windows/> (`winget install
   PostgreSQL.PostgreSQL.17`). It runs as a Windows service on **5432**.
   `tsvector` full-text search is built in — nothing extra for the sparse leg.
2. **pgvector 0.8.7 or later** — the vector extension isn't bundled. On Windows, build it once
   against your PostgreSQL install with the MSVC toolchain (per the official
   instructions at <https://github.com/pgvector/pgvector#windows>), or skip the
   build by pointing the connection string at a **managed Postgres** that ships
   pgvector as a click-to-enable extension (Azure Database for PostgreSQL
   Flexible Server, Supabase, Neon). On macOS/Linux, `brew install pgvector` or
   your package manager. Check the installed version after step 3 with
   `SELECT extversion FROM pg_extension WHERE extname = 'vector';`.
3. Create the database and enable the extension:

   ```sql
   CREATE DATABASE smartdocs;
   \c smartdocs
   CREATE EXTENSION IF NOT EXISTS vector;
   ```

4. Wire it up with a standard Npgsql connection string, e.g.
   `Host=localhost;Port=5432;Database=smartdocs;Username=postgres;Password=...`.

---

## 4. Qdrant (optional — alternate vector store)

An alternate to pgvector, used by `VectorDbComparison`, the Qdrant hybrid retriever,
the reindex tool's `--qdrant` backend and the `LocalReference` composition.

1. Download the **Qdrant 1.20.x** Windows release binary from
   <https://github.com/qdrant/qdrant/releases> (or the platform build for
   macOS/Linux) and run `qdrant.exe`. Keep the server on the same minor as the
   `Qdrant.Client` package (1.20.0, see ADR 0018); `GET /` returns the server
   version. It listens on **6333** (REST) and **6334**
   (gRPC) with an on-disk `./storage` folder.
2. Verify: `curl http://localhost:6333/healthz` and open the dashboard at
   <http://localhost:6333/dashboard>.
3. Wire it up with `AddSmartDocsQdrantVectorStore(...)` (gRPC host `localhost`,
   port `6334`) or `UseQdrant("http://localhost:6334")`.

Or use **Qdrant Cloud** and point the connection string at the managed endpoint.

---

## 5. Neo4j (optional — graph chapters)

Used by the graph store and the GraphRAG retrievers (Chapters 16 and 20).

1. Install **Neo4j Community** from <https://neo4j.com/download-center/>: the 5.26 LTS line
   (the Azure template pins `neo4j:5.26.32-community`; Java 17 or 21) or a 2026.x release
   (Java 21 or 25; the live runs of 2026-11-26 used 2026.10.2 on a Temurin 25 JRE, with
   `JAVA_HOME` pointing at it). Unzip, then drop the **APOC** plugin jar into `plugins/`
   and allow `apoc.*` in `conf/neo4j.conf`
   (`dbms.security.procedures.unrestricted=apoc.*`).
2. Set the initial password and start it:

   ```powershell
   bin\neo4j-admin dbms set-initial-password <your-password>
   bin\neo4j console
   ```

   Bolt listens on **7687**, the browser on <http://localhost:7474>.
3. Wire it up with `UseNeo4j("bolt://localhost:7687")` and your credentials.

Or use a free **Neo4j AuraDB** instance and point the Bolt URI at it — no local
install.

---

## 6. Redis (optional — distributed cache)

Chapter 24 demonstrates a distributed response cache. **You don't need Redis to run
Chapter 24** — omit `EnableCaching(...)` and the pipeline uses the in-memory cache it
ships with.

If you want the real thing on Windows, install **Memurai** (a native
Windows-service Redis-compatible server, <https://www.memurai.com>) or run
`redis-server` under **WSL2**. Either listens on **6379**. macOS/Linux:
`brew install redis` / your package manager. Wire it up with
`EnableCaching("localhost:6379")`.

---

## 7. Pointing SmartDocs.Api at these services

`SmartDocs.Api` reads one naming scheme, the same structured keys
`deploy/modules/appService.bicep` writes as App Service settings (`__` in an
environment variable is the `:` separator). Set them with `dotnet user-secrets`
or environment variables:

| Setting | Example (local) | Used for |
|---|---|---|
| `SmartDocs:Llm:Provider` / `Endpoint` / `ChatModel` / `EmbeddingModel` / `ApiKey` | `Ollama`, `http://localhost:11434` | chat and embedding clients |
| `SmartDocs:Retrieval:Backend` | `in-memory-demo` (Development default), `qdrant`, `azure-search` | the vector store |
| `SmartDocs:Retrieval:VectorSize` | `768` (nomic-embed-text) | required by `qdrant` and `azure-search` |
| `SmartDocs:Retrieval:Qdrant:Host` / `Collection` | `localhost`, `smartdocs-chunks` | gRPC on `Qdrant:Port` (6334); the readiness probe uses `Qdrant:HttpPort` (6333) |
| `SmartDocs:Retrieval:AzureSearch:Endpoint` / `IndexName` | `https://<name>.search.windows.net` | managed-identity search |
| `SmartDocs:Cache:Redis:Host` | `localhost:6379` | Redis cache and conversation store; TLS on port 6380 unless `Cache:Redis:Ssl` says otherwise |
| `SmartDocs:Cache:Redis:Authentication` / `ManagedIdentityClientId` | blank (local Redis without auth) | `EntraId` signs in with the managed identity (system-assigned unless a client id is set); Azure writes `EntraId` because `redis.bicep` enables Entra ID auth and hands out no access key |
| `SmartDocs:Audit:Cosmos:Endpoint` | | audit store (optional readiness probe) |
| `SmartDocs:Graph:Neo4j:Uri` / `Password` | `bolt://localhost:7687` | graph store (optional readiness probe; no graph retriever in this host) |
| `SmartDocs:AppConfig:Endpoint`, `SmartDocs:Storage:BlobEndpoint` | | optional readiness probes |

`tests/SmartDocs.IntegrationTests/Api/BicepSettingsBindingTests.cs` parses the Bicep
list and fails when a setting is added or renamed there without the API binding it.

`/health/ready` (the App Service health-check path) follows the composed
configuration. The LLM, the vector backend `Retrieval:Backend` selects (`qdrant` or
`azure-search`) and a configured Redis are **required**: unconfigured or unreachable
is `Unhealthy` and the endpoint answers **503**. Everything else (the unselected
backend, Cosmos, Neo4j, App Configuration, blob storage, an unset Redis) is
optional and reports `Degraded`, which still answers 200. So a local run is ready
only when Ollama (or your Azure OpenAI endpoint) answers, even in Development with
the `in-memory-demo` backend: stop Ollama and `/health/ready` answers 503.

Readiness proves **reachability only**. The Azure probes (OpenAI, AI Search, Cosmos,
App Configuration, Storage) send an unauthenticated GET and count any answer below
500 as up, so a wrong key, a mistyped deployment or index name, or a 404 from a bad
path still reads `Healthy`; those surface on the first real request. Redis is the
exception: its probe is a real set/get through the composed cache, so in Azure it
also proves the Entra ID sign-in and the data access policy `main.bicep` grants the
site and its staging slot.

---

## Integration tests

The integration tests hit locally-installed services on their default ports and
are **gated behind environment variables** so they're skipped unless you opt in
and the service is running:

| Env var | Service | Port |
|---|---|---|
| `RUN_OLLAMA_INTEGRATION=1` | Ollama | 11434 |
| `RUN_QDRANT_INTEGRATION=1` | Qdrant | 6334 |
| `RUN_AZURE_SEARCH_INTEGRATION=1` | Azure AI Search | (cloud) |
| `RUN_POSTGRES_INTEGRATION=1` + `POSTGRES_CONNECTION_STRING` | PostgreSQL + pgvector | 5432 |
| `RUN_NEO4J_INTEGRATION=1` + `NEO4J_URI`, `NEO4J_USER`, `NEO4J_PASSWORD` | Neo4j 5.26 or 2026.x | 7687 |
| `RUN_ONNX_INTEGRATION=1` + `ONNX_RERANKER_DIR` | none (a folder with the `bge-reranker-v2-m3` `model.onnx`, `model.onnx_data` and `sentencepiece.bpe.model`) | — |
| `RUN_BUILD_LABS=1` | none (builds the version-pair lab twice) | — |

```powershell
# Example: run the real-Ollama integration tests
$env:RUN_OLLAMA_INTEGRATION = "1"
dotnet test --filter "FullyQualifiedName~Ollama"
```

Unit and security tests need no services and run with a plain `dotnet test`.
Which of these gates have a recorded live run is in
[production-readiness.md](production-readiness.md) (level 4).

---

## Observability (optional)

The book's OpenTelemetry wiring (Chapter 24) exports to any OTLP endpoint but is
**off by default** — the code runs without a collector. If you want a local
dashboard, point the OTLP exporter at any OTLP-compatible receiver
(`OTEL_EXPORTER_OTLP_ENDPOINT`); none is required to run the samples.
