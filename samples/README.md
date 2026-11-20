# Samples — one runnable project per topic

Each folder is a self-contained, runnable demo named after its topic. The second
edition renumbered the chapters, so the folders no longer carry a chapter prefix;
the table gives the owning chapter, and [`docs/sample-map.json`](../docs/sample-map.json)
holds the same list in machine-readable form (the book's Appendix F reads it).

Run any of them with:

```bash
dotnet run --project samples/<folder>
```

| Folder | Chapter | What it shows |
|---|---|---|
| `HelloWorldRag` | 1 | 80-line single-file RAG: in-memory list, brute-force cosine, grounded answer. |
| `SkToMafMigration` | 2 | Semantic Kernel weather agent ported to a MAF ChatClientAgent with one tool. |
| `MeasuredBaseline` | 3 | Recorded HR gold-set run (schema 4 JSONL) and a paired K=3 / K=5 comparison. |
| `EmbeddingBenchmarks` | 4 | Latency and similarity-margin benchmark of local Ollama embedding models. |
| `ReliableIngestion` | 5 | Document and index-generation lifecycles over durable file registries. |
| `ChunkingPlayground` | 6 | Every chunking strategy side by side over HR, legal and C# documents. |
| `ContextualRetrievalDemo` | 6 | Four-rung contextual-retrieval ladder measured at passage level. |
| `VectorDbComparison` | 8 | One corpus through every IVectorStore backend: p50/p95 latency and recall@10. |
| `IndexingStrategies` | 9 | Recall@k of the chunk, sub-chunk, summary and query indexing strategies. |
| `RetrieverEval` | 10 | Dense, BM25 and hybrid (RRF) recall@10 on a 50-query gold set. |
| `RerankingEval` | 11 | Baseline, LLM and Cohere rerank arms over one gold set. |
| `AuthorizationBoundaries` | 13 | Two tenants, one DisclosureGuard at every trust crossing. |
| `AzureAiSearchAgent` | 17 | ChatClientAgent over an Azure AI Search hybrid store (offline stand-in retriever). |
| `ChatMessageInjector` | 18 | Two ways to load retrieved chunks into an agent before the first turn. |
| `VectorlessRetrieval` | 19 | Structural, vector and hybrid-routed recall over a GDPR-like corpus. |
| `LazyGraphRagDemo` | 20 | Both GraphRAG modes over one in-memory graph, fully offline. |
| `McpHttpServer` | 21 | Streamable HTTP MCP server behind JWT bearer authentication (prod host). |
| `McpServer` | 21 | Offline stdio MCP server exposing SmartDocs retrieval as tools (dev host). |
| `MultiAgentOrchestration` | 22 | 4-agent linear workflow (Researcher → Analyst → FactChecker → Writer). |
| `GroundTruthEval` | 23 | MAF evaluation framework: EvalItem, EvalChecks and a function evaluator. |
| `MeaiEvaluation` | 23 | Microsoft.Extensions.AI.Evaluation scoring of RAG answers, offline. |
| `SafetyEval` | 23 | Offline prompt-injection canary plus guarded Foundry safety evaluators. |
| `AotMcpServer` | 24 | Minimal Native AOT MCP server over stdio. |
| `DriftAdapterMigration` | 25 | Embedding-model upgrade with a fitted drift adapter, measured against a full re-embed. |
| `HumanInTheLoopApproval` | 26 | Tool approvals as testable permissions with ToolApprovalAgent. |
| `SecureAzureRag` | 26 | Keyless Entra auth and a secure Azure AI Search configuration. |
| `TrustByDesign` | 27 | Audit log, GDPR erasure across generations, signed receipt and replay on the compliance types. |
| `FailureLabs` | 28 | Four production failures, each runnable broken and fixed. |
| `FailureLabs.VersionPair` | 28 | OpenAI / MEAI version-pair lab built under two pin sets. |
| `VerticalSliceVariant` | 29 | The SmartDocs pipeline organized by feature folder instead of by layer. |

Notes:

- `FailureLabs.VersionPair` is not in the solution. Its project is `VersionPairLab.csproj`,
  run once per pin set with `--property:LabVariant=Broken` (exit code 3) and
  `--property:LabVariant=Fixed` (exit code 0); see its [README](FailureLabs.VersionPair/README.md).
- `McpHttpServer` links the corpus, stubs and composition of `McpServer`, so the two
  MCP hosts serve the same offline pipeline.
- Samples that need a live service (Ollama, Qdrant, Azure, Cohere, Foundry) say so in
  their `Program.cs` header and skip that leg, or the whole run, when it is not configured.
- **Sample run gate.** `tests/SmartDocs.UnitTests/Samples/SampleRunSmokeTests.cs`
  (`Category=SampleRun`, its own CI step) runs every sample in the table except two, with
  Ollama pointed at a closed port and no cloud settings: console samples run to the
  end and must exit 0, `McpHttpServer` and `VerticalSliceVariant` are started on a
  free port and probed over HTTP, and `McpServer` and `AotMcpServer` answer an MCP
  `initialize` and `tools/list` over stdio. Build the solution first, then
  `dotnet test tests/SmartDocs.UnitTests --filter Category=SampleRun`.
- **Need a live service, so not in the gate:** `EmbeddingBenchmarks` (Ollama with
  `nomic-embed-text`; it stops with a connection error without one) and
  `FailureLabs.VersionPair` (outside the solution; run by its own CI step).
- **Optional live legs, offline path in the gate:** `HelloWorldRag`,
  `SkToMafMigration` and `ChunkingPlayground` (Ollama), `IndexingStrategies` and
  `RetrieverEval` (Ollama with `CH07_USE_OLLAMA=1` / `CH08_USE_OLLAMA=1`),
  `ContextualRetrievalDemo --contextualizer configured` (Ollama chat model),
  `VectorDbComparison` (Qdrant with `RUN_QDRANT_INTEGRATION=1`, Azure AI Search),
  `RerankingEval` (Cohere), `SafetyEval` (Azure AI Foundry) and `SecureAzureRag`
  (Azure OpenAI, Azure AI Search, Content Safety).
