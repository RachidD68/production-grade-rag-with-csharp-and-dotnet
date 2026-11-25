# Chapter reference

Detailed reference material moved out of the book's chapters; one file per chapter or appendix that needed one (Chapter 19 has none; Chapters 1, 23 and 24 have two, Chapter 2 has four).

The second edition keeps each chapter centered on a decision, a failure mode, a
measurement and a path through the code. The lower-level material that used to
sit in the chapter text lives here instead: type and contract catalogs, option
tables, exhaustive qualification notes and the caveats that apply to one class
rather than to the design. Each chapter ends its relevant section with a
one-sentence pointer to its file.

Each file is named after its chapter (`chNN-`) or appendix (`appX-`), using the
numbers in the book's chapter registry.

| Chapter or appendix | File | What it holds |
|---|---|---|
| Chapter 1, Choosing RAG for the Right Problem | [ch01-hello-world-wiring.md](ch01-hello-world-wiring.md) | Two details of the Hello World wiring |
| Chapter 1, Choosing RAG for the Right Problem | [ch01-rag-evolution-timeline.md](ch01-rag-evolution-timeline.md) | The RAG evolution timeline |
| Chapter 2, The .NET Toolkit and Reproducible Environments | [ch02-cohort-history.md](ch02-cohort-history.md) | How the dependency cohort got here |
| Chapter 2, The .NET Toolkit and Reproducible Environments | [ch02-maf-preview-breaks.md](ch02-maf-preview-breaks.md) | Moving off a MAF preview |
| Chapter 2, The .NET Toolkit and Reproducible Environments | [ch02-package-map.md](ch02-package-map.md) | The package map |
| Chapter 2, The .NET Toolkit and Reproducible Environments | [ch02-solution-layout.md](ch02-solution-layout.md) | The solution layout, project by project |
| Chapter 3, Your First Measured RAG Baseline | [ch03-run-records.md](ch03-run-records.md) | Run records and retrieval units |
| Chapter 4, Embeddings and Retrieval Benchmarks | [ch04-embedding-service-internals.md](ch04-embedding-service-internals.md) | EmbeddingService and EmbeddingCache internals |
| Chapter 5, Document Contracts and Reliable Ingestion | [ch05-registry-reference.md](ch05-registry-reference.md) | Document contract and registry details |
| Chapter 6, Chunking and Contextual Retrieval | [ch06-contextual-ladder-internals.md](ch06-contextual-ladder-internals.md) | Inside the ContextualRetrievalDemo ladder |
| Chapter 7, Multimodal Evidence from Documents | [ch07-multimodal-storage-notes.md](ch07-multimodal-storage-notes.md) | Locator storage and late-interaction notes |
| Chapter 8, Vector Indexes and Storage Decisions | [ch08-vector-store-notes.md](ch08-vector-store-notes.md) | Vector store notes and recorded runs |
| Chapter 9, Indexing Representations and Parent Evidence | [ch09-indexing-reference.md](ch09-indexing-reference.md) | Indexing strategies: cost knobs and pipeline routing |
| Chapter 10, Dense, Lexical, and Hybrid Retrieval | [ch10-fusion-and-retriever-wiring.md](ch10-fusion-and-retriever-wiring.md) | Fusion strategies, over-fetch constants and retriever wiring |
| Chapter 11, Reranking and Evidence Selection | [ch11-reranker-landscape-and-registration.md](ch11-reranker-landscape-and-registration.md) | Reranker landscape and `AddSmartDocsReranking` registration |
| Chapter 12, Context Assembly, Citations, and Streaming | [ch12-citation-evidence-and-agent-search.md](ch12-citation-evidence-and-agent-search.md) | Citation evidence types and the agent search provider |
| Chapter 13, Authorization Across the RAG Pipeline | [ch13-authorization-reference.md](ch13-authorization-reference.md) | Authorization: denial reasons, entitlement sources, reader-path wiring and boundary tests |
| Chapter 14, Metadata Filters and Query Construction | [ch14-filter-compilers.md](ch14-filter-compilers.md) | Metadata filters: row stamps, compiler behavior, operators and conformance status |
| Chapter 15, Routing and Conversational Retrieval | [ch15-routing-reference.md](ch15-routing-reference.md) | Routing and conversational retrieval: router constants, failure strings, metrics and model routing |
| Chapter 16, Graph Data and Entity Resolution | [ch16-graph-tenancy-and-backends.md](ch16-graph-tenancy-and-backends.md) | Graph data: tenant-scoped traversal, the store contract, server notes and alternative backends |
| Chapter 17, Hybrid Backends in Practice | [ch17-hybrid-backend-notes.md](ch17-hybrid-backend-notes.md) | Hybrid backends: row keys, tuning knobs, live-test status and the roads not taken |
| Chapter 18, Measured RAG Enhancements | [ch18-pre-injection-by-hand.md](ch18-pre-injection-by-hand.md) | Chunk pre-injection by hand (`RunWithInjectedChunksAsync`) |
| Chapter 20, GraphRAG and Deferred Graph Retrieval | [ch20-graphrag-published-vs-repo.md](ch20-graphrag-published-vs-repo.md) | Published GraphRAG versus the SmartDocs adaptation |
| Chapter 21, MCP Contracts and Secure Boundaries | [ch21-mcp-protocol-and-release-notes.md](ch21-mcp-protocol-and-release-notes.md) | MCP protocol details and release notes behind Chapter 21 |
| Chapter 22, Bounded Agents, Workflows, and Memory | [ch22-maf-surfaces-not-wired.md](ch22-maf-surfaces-not-wired.md) | Agent Framework surfaces SmartDocs does not wire |
| Chapter 23, Evaluation and Release Decisions | [ch23-evaluation-types.md](ch23-evaluation-types.md) | SmartDocs evaluation types and sources |
| Chapter 23, Evaluation and Release Decisions | [ch23-meai-evaluation-catalog.md](ch23-meai-evaluation-catalog.md) | The Microsoft.Extensions.AI.Evaluation catalog |
| Chapter 24, Latency, Cost, Caching, and Backpressure | [ch24-performance-types.md](ch24-performance-types.md) | Performance registration, policies and telemetry types |
| Chapter 24, Latency, Cost, Caching, and Backpressure | [ch24-vendor-pricing-2026-11.md](ch24-vendor-pricing-2026-11.md) | Vendor prices and prompt-caching rules (November 2026) |
| Chapter 25, Freshness, Generations, and Model Migration | [ch25-freshness-types.md](ch25-freshness-types.md) | Freshness, backfill and erasure types |
| Chapter 26, Security Testing and Incident Response | [ch26-security-reference.md](ch26-security-reference.md) | Security frameworks, approval guarantees and keyless wiring |
| Chapter 27, Governance and Evidence of Compliance | [ch27-governance-reference.md](ch27-governance-reference.md) | High-risk conformity steps, the Annex IV dossier and catalog tooling |
| Chapter 28, Production Failure Labs | [ch28-failure-lab-internals.md](ch28-failure-lab-internals.md) | Failure-lab build and evidence details |
| Chapter 29, The Reproducible Production Capstone | [ch29-capstone-reference.md](ch29-capstone-reference.md) | Composition types, the Azure resource list, packaging and wiring notes |
| Appendix A, Solutions | [appa-solutions-listings.md](appa-solutions-listings.md) | Reader-code listings for the worked solutions |
| Appendix C, Backend Comparison Workbook | [appc-comparison-workbook.md](appc-comparison-workbook.md) | The backend comparison workbook |
| Appendix D, Embedding Experiment Protocol | [appd-embedding-landscape-2026-11.md](appd-embedding-landscape-2026-11.md) | The embedding landscape, November 2026 |
| Appendix E, Python to .NET Rosetta | [appe-python-rosetta-notes.md](appe-python-rosetta-notes.md) | Python-to-.NET Rosetta notes |
| Appendix F, Companion Repository Guide | [appf-per-chapter-code-map.md](appf-per-chapter-code-map.md) | Per-chapter code map |
| Appendix G, Debugging Checklist | [appg-maf-off-path-notes.md](appg-maf-off-path-notes.md) | Framework and SDK notes off the SmartDocs path |
| Appendix H, Prompt Engineering Patterns | [apph-prompt-parsing-notes.md](apph-prompt-parsing-notes.md) | How the callers parse two index-time prompts |

Related pages:

- [production-readiness.md](../production-readiness.md): what the repository
  proves at each confidence level, and the single table of known gaps.
- [samples/README.md](../../samples/README.md) and
  [sample-map.json](../sample-map.json): which sample belongs to which chapter.
- [decisions/](../decisions/) and [qualification/](../qualification/): dated
  records, kept as written.
