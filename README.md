# Production-Grade RAG with C# and .NET

<p align="center">
  <img src="assets/cover-front.png" alt="Production-Grade RAG with C# and .NET — cover" width="420">
</p>

<p align="center"><strong>Building Retrieval-Augmented Generation Systems with C#, the Microsoft Agent Framework, and Azure</strong></p>

<p align="center"><em>From a Hello-World retriever in ten minutes to an evaluated, secured, compliant RAG system running on Azure — in C# 14 and .NET 10.</em></p>

<p align="center"><strong>📖 <a href="https://leanpub.com/production-graderagwithcsandnet">Read it on Leanpub</a> — pay what you want.</strong></p>

<p align="center"><sub>The book itself ships through Leanpub. This repository hosts the companion code, errata, and reader feedback.</sub></p>

---

## What's in this book

**Retrieval-Augmented Generation** is how you make a language model answer from *your* documents instead of improvising from its training data. This book builds one production system — **Contoso SmartDocs** — across twenty-nine chapters, entirely in **C# 14 / .NET 10**, on the **Microsoft Agent Framework** and **Microsoft.Extensions.AI**.

Across seven parts you go from a ten-minute Hello-World RAG through the whole pipeline — embeddings, chunking with Anthropic's Contextual Retrieval, multimodal content, vector databases, indexing, retrieval, reranking, and first-class SSE streaming — into query intelligence, graph and hybrid storage, and the modern design patterns: HyDE, RAPTOR, RAG-Fusion, Self-RAG, CRAG, Vectorless, GraphRAG, LazyGraphRAG, MCP-served retrieval, and multi-agent orchestration. The last third is the part most RAG books skip: evaluation, latency and cost, freshness and drift, security, trust and compliance, and a capstone that ships to Azure with Bicep, runbooks, and an eval gate in CI.

Every code listing is anchored in a runnable project in this repository, every package is pinned centrally, and the whole solution builds warnings-as-errors with its full test suite green.

> **Editions.** First-edition readers (MAF 1.20.0): use the [`edition-1`](../../tree/edition-1) branch, which also carries the [first-edition errata](../../blob/edition-1/ERRATA.md). This branch tracks the second edition, now in preparation, on **MAF 1.28.0**.

## What production-grade means here

SmartDocs is a reference architecture with production disciplines, not a turnkey deployment. The disciplines are built and tested: tenant-scoped retrieval that fails closed, index generations with publish and rollback, a regression gate on a recorded eval baseline, audit and erasure paths, pinned packages and warnings-as-errors builds. A green test run and a passing offline gate prove the code still does what it did when the baseline was recorded; they do not prove answer quality with a real model, a qualified live service or a working Azure deployment. [`docs/production-readiness.md`](docs/production-readiness.md) separates those five levels of confidence and lists every known gap in one table.

## Table of Contents

| # | Chapter | Part |
|---|---------|------|
| 1 | Choosing RAG for the Right Problem | **I — Foundations** |
| 2 | The .NET Toolkit and Reproducible Environments | I |
| 3 | Your First Measured RAG Baseline | I |
| 4 | Embeddings and Retrieval Benchmarks | **II — The RAG Pipeline** |
| 5 | Document Contracts and Reliable Ingestion | II |
| 6 | Chunking and Contextual Retrieval | II |
| 7 | Multimodal Evidence from Documents | II |
| 8 | Vector Indexes and Storage Decisions | II |
| 9 | Indexing Representations and Parent Evidence | II |
| 10 | Dense, Lexical, and Hybrid Retrieval | II |
| 11 | Reranking and Evidence Selection | II |
| 12 | Context Assembly, Citations, and Streaming | II |
| 13 | Authorization Across the RAG Pipeline | **III — Access and Query Intelligence** |
| 14 | Metadata Filters and Query Construction | III |
| 15 | Routing and Conversational Retrieval | III |
| 16 | Graph Data and Entity Resolution | **IV — Graph and Hybrid Storage** |
| 17 | Hybrid Backends in Practice | IV |
| 18 | Measured RAG Enhancements | **V — RAG Design Patterns** |
| 19 | Structural and Vectorless Retrieval | V |
| 20 | GraphRAG and Deferred Graph Retrieval | V |
| 21 | MCP Contracts and Secure Boundaries | V |
| 22 | Bounded Agents, Workflows, and Memory | V |
| 23 | Evaluation and Release Decisions | **VI — Production Concerns** |
| 24 | Latency, Cost, Caching, and Backpressure | VI |
| 25 | Freshness, Generations, and Model Migration | VI |
| 26 | Security Testing and Incident Response | VI |
| 27 | Governance and Evidence of Compliance | VI |
| 28 | Production Failure Labs | VI |
| 29 | The Reproducible Production Capstone | **VII — Capstone Project** |

Nine appendices follow: worked exercise solutions, a design-pattern quick reference, a vector-database comparison, an embedding benchmark, a Python-to-.NET Rosetta stone, this repository's tour, a production debugging checklist, prompt-engineering patterns, and the math behind RAG.

---

## Companion code

### Target stack

- **.NET 10** (LTS) / **C# 14**
- **Microsoft Agent Framework 1.28.0**
- **Microsoft.Extensions.AI 10.11.1**, **ModelContextProtocol 2.4.0**
- .NET runtime **10.0.15** or later (November 2026 servicing)
- Visual Studio 2026, or VS Code with the C# Dev Kit

Every package version is pinned centrally in `Directory.Packages.props` (Central Package Management); individual `.csproj` files reference packages without version numbers.

> The solution, projects, and namespaces sit under the `RAG-in-DotNet` / `SmartDocs` identifiers — that is the code path; the title above is the reader-facing brand.

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) or later. The projects target `net10.0`; `global.json` rolls forward to the newest installed SDK (the second edition is built with SDK 11.0.100), and `LangVersion` is pinned to 14 so a newer compiler does not change the language.
- **[Ollama](https://ollama.com)** — the default provider, so the samples cost nothing and need no API key. The samples also support Azure OpenAI; Chapter 2 covers the switch.

Everything installs **natively — there is no Docker**. The API's offline composition and the whole test suite need no service and no key at all; Ollama is the first service the samples and the `LocalReference` composition use:

```bash
ollama pull nomic-embed-text
ollama pull llama3.2
```

Persistent stores — PostgreSQL + pgvector, Qdrant, Neo4j, Redis — are **optional**, installed only for the chapters that use them. Per-service steps, ports, and the `RUN_*_INTEGRATION` test gates are in [`docs/local-setup.md`](docs/local-setup.md).

### Clone & build

```bash
git clone https://github.com/RachidD68/production-grade-rag-with-csharp-and-dotnet.git
cd production-grade-rag-with-csharp-and-dotnet
dotnet build RAG-in-DotNet.slnx
dotnet test
```

Open `RAG-in-DotNet.slnx` once and every project loads together. On a clean clone with no local services, `dotnet test RAG-in-DotNet.slnx -c Release` reports **2008 passed, 33 skipped, 0 failed** (the D7 freeze run of 2026-11-20 reported 1992 passed, 33 skipped, [`docs/qualification/maf-1.28.md`](docs/qualification/maf-1.28.md); the 2026-11-22 run, after the eval runner gained its release floor and `ReleaseFloorTests`, reports 2008 passed, 33 skipped, 0 failed). The 33 skips are the ONNX real-model test, which stays skipped until you supply the bge-reranker-v2-m3 model files and remove its `Skip`; 30 live-service tests (Qdrant, Azure AI Search, PostgreSQL, Ollama and Neo4j), each naming the `RUN_*_INTEGRATION=1` gate and the service it needs; and the two version-pair failure-lab tests, which build a second project and run only with `RUN_BUILD_LABS=1`; see `docs/local-setup.md`.

### Run a sample

```bash
# Chapter 1: the 10-minute Hello-World RAG
dotnet run --project samples/HelloWorldRag

# The Minimal API, offline (OfflineDemo): /health/composition shows how it was composed
dotnet run --project src/SmartDocs.Api
```

First generate the synthetic Contoso corpus (six document silos) if a sample needs it:

```bash
dotnet run --project tools/generate-dataset -- --small --output data
```

### What each profile runs

`SmartDocs.Api` starts as one of three named compositions, chosen with `SmartDocs:Composition`. Startup checks the configuration against the profile and refuses to start, naming every failed check; `GET /health/composition` reports the checks and the revocation SLA the host runs with.

| | `OfflineDemo` | `LocalReference` | `AzureReference` |
|---|---|---|---|
| For | readers without keys; Development only (the default there) | a developer machine or a staging box | Azure, any environment |
| Model | offline extractive client and hashing embeddings: no key, no network | Ollama | Azure OpenAI |
| Vectors | the seeded demo corpus, in memory | Qdrant | Azure AI Search or Qdrant |
| Document and generation registries | in memory, reseeded on start | durable file journals written by the reindex job | the same, on the App Service shared mount |
| Callers | none: one fixed demo subject (tenant `contoso-demo`) | JWT bearer; entitlements from a revocable `entitlements.json` | Entra ID JWT; entitlements from the token's claims |
| Revocation SLA | ≤ 30 s (entitlement cache TTL) | ≤ 2 s file reload + 30 s TTL | token lifetime + 30 s entitlement cache TTL |
| Cache | in process | in process | Redis |

The settings each profile needs, how to run it, and the startup checks are in [`docs/compositions.md`](docs/compositions.md). Where SmartDocs decides what a caller may see is in [`docs/authorization.md`](docs/authorization.md).

### Configuration

Provider settings live in `appsettings.json` (the API's own file selects the `Offline` provider, for `OfflineDemo`); secrets belong in a gitignored `appsettings.local.json` or in [.NET User Secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) — never in source control. Without a setting, the provider is Ollama on `http://localhost:11434`. To switch to Azure OpenAI:

```bash
dotnet user-secrets set "SmartDocs:Llm:Provider" "AzureOpenAI"
dotnet user-secrets set "SmartDocs:Llm:Endpoint" "https://YOUR-RESOURCE.openai.azure.com/"
dotnet user-secrets set "SmartDocs:Llm:ApiKey" "YOUR-KEY"
```

The API also checks the provider against its composition: `OfflineDemo` accepts only `Offline`, so the API takes Ollama under `LocalReference` and Azure OpenAI under `AzureReference` (see [`docs/compositions.md`](docs/compositions.md)).

Embedding dimensions differ between providers (`nomic-embed-text` is 768, `text-embedding-3-small` is 1536), and vector collections are dimension-bound — switching providers means re-embedding the corpus. Chapter 25 (*Freshness, Generations, and Model Migration*) makes that an explicit lesson rather than an accident.

### Repository layout

| Folder | Chapter | Topic |
|--------|---------|-------|
| `src/SmartDocs.Core/` | 1–2, 13–14 | Domain models, the `IVectorStore` / `IRetriever` ports, DI, metadata filters |
| `src/SmartDocs.Ingestion/` | 4–7, 9 | Parsing, chunking, Contextual Retrieval, embeddings, indexing |
| `src/SmartDocs.Retrieval/` | 8, 10, 16–20 | Dense, sparse, hybrid, graph, and vectorless retrievers; vector stores |
| `src/SmartDocs.Retrieval.{Qdrant,Postgres,AzureSearch}/` | 17 | Backend leaf packages over the hybrid retrievers |
| `src/SmartDocs.Reranking/` (+ `.Cohere`, `.Onnx`) | 11 | Cohere, ONNX cross-encoder, and LLM rerankers |
| `src/SmartDocs.Routing/` | 14–15 | Query construction, self-query, routing, conversational rewriting |
| `src/SmartDocs.Generation/` | 12 | Prompt templates, context assembly, citation tracking |
| `src/SmartDocs.Agents/` | 22 | `ChatClientAgent`, tools, the Workflow graph, agentic memory |
| `src/SmartDocs.Mcp/` | 21 | MCP server tools and resources |
| `src/SmartDocs.Security/` | 13, 26 | Sanitization, injection detection, redaction, hash-chained audit |
| `src/SmartDocs.Evaluation/` | 23 | Retrieval / generation metrics, statistical significance |
| `src/SmartDocs.Operations/` | 25, 27 | Freshness, drift adapter, GDPR erasure, compliance |
| `src/SmartDocs.Performance/` | 24 | Caching, SIMD cosine, Polly, OpenTelemetry, cost metering |
| `src/SmartDocs.Api/` | 12, 29 | ASP.NET Core Minimal API with first-class SSE streaming |
| `src/SmartDocs.Dashboard/` | 12 | Blazor Server client for the streaming endpoint (the `Ask` page over the Blazor template) |
| `samples/` | 1–29 | One runnable micro-project per chapter that has one (map: `docs/sample-map.json`) |
| `tests/` | — | xUnit test projects: unit, security (25-case red team), evaluation, failure labs, integration (live-service tests skip without their service); the current count is under *Clone & build* |
| `tools/` | 23, 25, 29 | Dataset generator, eval-runner (`--gate`), smoke/load test, reindex |
| `deploy/` | 29 | Bicep templates, prod deployment and NuGet publish workflows |
| `docs/` | — | Production readiness, local setup, named compositions, authorization boundaries, architecture, ADRs, qualification records, runbooks, preflight checklist, per-chapter reference (`docs/reference/`), first-edition history (`docs/history/`) |

## A note on the workflow badges

`ci` — build, test, format and the offline eval gate, across Ubuntu and Windows — is the
workflow that gates this repository. The same commands pass locally at the freeze (see
*Clone & build*).

**`deploy-prod` fails here, on purpose-ish.** It is the reference deployment pipeline from
Chapter 29 (*The Reproducible Production Capstone*), published so you can read it. It is not connected to a live Azure subscription:
this repository holds no Azure credentials, so `azure/login` has nothing to authenticate with
and the deploy jobs fail on every push to `main`. That is a configuration gap, not a broken
pipeline — the workflow is exactly what the chapter describes. Point it at your own
subscription (a federated OIDC credential plus `prod`/`staging` GitHub Environments) and it
runs as written; the other settings it needs (resource groups, the `SMARTDOCS_API_CLIENT_ID`
variable) are listed in [`docs/production-readiness.md`](docs/production-readiness.md#known-limitations).

`publish-nuget` only fires when a GitHub Release is published, which is the deliberate,
human-gated step that ships the packages.

## Errata & feedback

Spotted a typo, a code sample that won't compile, or an outdated API? Please open an [**errata report**](../../issues/new?template=errata.yml). Reader corrections are how the book gets better.

## License

Companion code released under the [MIT License](LICENSE). The book text is © 2026 Rachid Dahir and distributed via [Leanpub](https://leanpub.com/production-graderagwithcsandnet).
