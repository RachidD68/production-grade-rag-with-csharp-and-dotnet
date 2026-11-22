# Appendix F reference: per-chapter code map

Moved out of Appendix F (Companion Repository Guide) of the second edition. The
appendix keeps one line per Part naming the folders; this page keeps the full
list of folders and types each chapter leans on, in reading order. Samples are
listed in [samples/README.md](../../samples/README.md) and
[sample-map.json](../sample-map.json), not here.

Chapter numbers follow the second edition (29 chapters in 7 Parts). For the
first-edition numbering, see [history/chapter-map-first-edition.md](../history/chapter-map-first-edition.md).

## Part I, Foundations

- **Chapter 1, choosing RAG:** the single-file `HelloWorldRag` sample, nothing
  else. The point is how little a first RAG needs.
- **Chapter 2, toolkit and environments:** `src/SmartDocs.Core/DependencyInjection/`
  (`ServiceCollectionExtensions.AddSmartDocsCore`) for the service registrations
  and `src/SmartDocs.Core/Configuration/LlmClientOptions.cs` for the provider
  switch; `src/SmartDocs.Core/Offline/` for `OfflineExtractiveChatClient` and
  `HashingEmbeddingGenerator`, the clients that make `OfflineDemo` keyless;
  `global.json` and `Directory.Packages.props` for the reproducible toolchain.
- **Chapter 3, the measured baseline:** `src/SmartDocs.Evaluation/Runs/` for the
  recorded-run model (`EvalRunRecord`, `EvalCaseRecord`, `IEvalResultRecorder`
  and `JsonlEvalResultRecorder`), `PassageMetrics`, `PairedComparer` and
  `PairedGate`.

## Part II, The RAG Pipeline

- **Chapter 4, embeddings:** `src/SmartDocs.Ingestion/Embeddings/` for
  `EmbeddingService` and `BatchEmbeddingPipeline`.
- **Chapter 5, document contracts:** `src/SmartDocs.Core/Registry/`
  (`IDocumentRegistry`, erasure tombstones) and `src/SmartDocs.Core/Generations/`
  for the contracts; `src/SmartDocs.Ingestion/Registry/`, `Generations/`
  (`IndexGenerationLifecycle`), `Publication/` (`DocumentPublicationService`) and
  `Persistence/` (the JSONL journals) for the durable implementations.
- **Chapter 6, chunking:** `src/SmartDocs.Ingestion/Chunking/` for
  `FixedSizeChunker`, `SentenceChunker`, `RecursiveCharacterChunker`,
  `SemanticChunker`, `CodeFileChunker`, `TokenAwareChunker` and `ContextualChunker`.
- **Chapter 7, multimodal:** `src/SmartDocs.Ingestion/Multimodal/` for the PdfPig
  image extractor, `ImageCaptioner` and `MultimodalChunker`.
- **Chapter 8, vector indexes:** `src/SmartDocs.Core/Documents/DocumentChunk.cs`
  for the schema and `src/SmartDocs.Retrieval/VectorStores/` for
  `InMemoryVectorStore`, `QdrantVectorStore` and `AzureAiSearchVectorStore`.
  Postgres has no vector-store adapter: it is reached through
  `PostgresHybridRetriever`, an `IRetriever`.
- **Chapter 9, indexing representations:** `src/SmartDocs.Ingestion/Indexing/` for
  the indexing strategies and `IndexingPipelineBuilder`.
- **Chapter 10, dense, lexical and hybrid:** `src/SmartDocs.Retrieval/` for
  `DenseRetriever`, `SparseRetriever` (in-process BM25), `HybridRetriever` and
  `RrfMerger`.
- **Chapter 11, reranking:** `src/SmartDocs.Reranking/` holds `IReranker`,
  `NoOpReranker`, `LlmRerank`, `CohereReranker` and `OnnxCrossEncoderReranker`.
  Only the ONNX model is separate (`BgeOnnxCrossEncoderModel` in
  `SmartDocs.Reranking.Onnx`), so the ONNX Runtime dependency stays opt-in.
  `SmartDocs.Reranking.Cohere` is a type-forwarding facade, a packaging decision
  rather than a second implementation.
- **Chapter 12, context assembly and streaming:** `src/SmartDocs.Generation/` for
  `RagPipeline` (`AskAsync` and `AskStreamingAsync`), `IRagPipeline`,
  `PromptTemplateEngine` and `Citations/`; the `/api/ask` and `/api/ask/stream`
  endpoints are in `src/SmartDocs.Api/Program.cs`. `src/SmartDocs.Dashboard` is the
  Blazor Server template plus an `Ask` page that streams `/api/ask/stream`.

## Part III, Access and Query Intelligence

- **Chapter 13, authorization:** `src/SmartDocs.Core/Authorization/`
  (`RetrievalContext`, `Entitlements`, `IDisclosureGuard`),
  `src/SmartDocs.Security/Authorization/` (`DisclosureGuard` and the file and
  claims entitlement sources), `src/SmartDocs.Retrieval/Authorization/`
  (`AuthorizedVectorStore`, `AuthorizingRetriever`) and
  `src/SmartDocs.Api/Composition/RetrievalScopeMiddleware.cs`.
  [authorization.md](../authorization.md) lists every boundary.
- **Chapter 14, metadata filters:** `src/SmartDocs.Core/Filtering/MetadataFilter.cs`,
  the backend compilers in `src/SmartDocs.Retrieval/Filtering/`, and
  `QueryConstructor` and `SelfQueryRetriever` in `src/SmartDocs.Routing/Filtering/`.
- **Chapter 15, routing:** `src/SmartDocs.Routing/` for `Routers.cs`,
  `HybridRouter`, `RoutingMetrics` and `ConversationalQueryRewriter`.

## Part IV, Graph and Hybrid Storage

- **Chapter 16, graph data:** `src/SmartDocs.Retrieval/Graph/` for `IGraphStore`,
  `Neo4jGraphStore`, `EntityExtractor`, `GraphRetriever` and
  `DocumentToGraphPipeline`.
- **Chapter 17, hybrid backends:** `src/SmartDocs.Retrieval/Hybrid/` for
  `PostgresHybridRetriever`, `QdrantHybridRetriever` and
  `AzureAiSearchHybridRetriever`, published as the `SmartDocs.Retrieval.Postgres`,
  `.Qdrant` and `.AzureSearch` facades.

## Part V, RAG Design Patterns

- **Chapter 18, measured enhancements:** `src/SmartDocs.Retrieval/Decorators/` for
  `HydeRetriever`, `StepBackRetriever`, `CragRetriever` and `RagFusionRetriever`;
  `SelfRagDecider` in `SmartDocs.Routing`; `RetrievedChunksContextProvider` in
  `SmartDocs.Agents`.
- **Chapter 19, structural retrieval:** `src/SmartDocs.Retrieval/Vectorless/` for
  `StructuralIndex` and `StructuralRetriever`.
- **Chapter 20, GraphRAG:** `src/SmartDocs.Retrieval/Graph/` for
  `GraphRagPipeline`, `LazyGraphRagRetriever`, `ISummaryCache` and
  `CommunitySummaryIndexer`.
- **Chapter 21, MCP:** `src/SmartDocs.Mcp/` for the tools (`SearchTool`,
  `GetChunkTool`, `GraphSearchTool`, `IngestTool`), `ChunkResource` and
  `McpBoundary`, which puts every call inside a retrieval scope.
- **Chapter 22, agents and workflows:** `src/SmartDocs.Agents/` for
  `SmartDocsAgent`, `MultiAgentWorkflow`, `Workflows/ReusableResearchWorkflow`,
  `Sessions/` (`FileAgentSessionStore`), `Approvals/ToolPermissionPolicy`,
  `Guardrails/` and `Memory/SmartDocsMemoryProvider`.

## Part VI, Production Concerns

- **Chapter 23, evaluation:** `src/SmartDocs.Evaluation/` for
  `RetrievalEvaluator`, `GenerationEvaluator` and `StatisticalSignificance`;
  `tools/eval-runner` with its regression gate (`--gate`, `--baseline`, compared
  with the committed `eval-baseline.json`) and its absolute release floor
  (`--min-pass-rate`, `--min-correctness`, in `ReleaseFloor.cs`). The `ci` and
  `deploy-prod` workflows run the offline regression gate only; the floor is
  meant for a real-model run ([qualification/real-model-eval.md](../qualification/real-model-eval.md)).
- **Chapter 24, latency and cost:** `src/SmartDocs.Performance/` for the caches
  (`QueryCache`, `ResponseCache`, `RetrievalCache`, `EmbeddingCache`, with
  `Caching/` for the scoped keys and reauthorization on read), `Cost/`,
  `Observability/`, `PollyPolicies` and `ResilienceWiring`;
  `src/SmartDocs.Operations/Budgeting/` for `BudgetEnforcingPipeline`.
  `CosineKernel` stays in `SmartDocs.Core/Numerics` because the retrievers depend
  on it.
- **Chapter 25, freshness and generations:** `src/SmartDocs.Operations/` for
  `DriftAdapter`, `BackfillScheduler`, `MinHashDeduplicator` and `Generations/`
  (the reindex commands and `RetrievalEvaluationGate`); `tools/SmartDocs.Reindex`
  for the CLI; `FreshnessEvaluator` in `SmartDocs.Performance`; the event-driven
  path (`IChangeFeed`, `IngestEventConsumer`, `DocumentReingestService`) in
  `src/SmartDocs.Ingestion/Events/`.
  [runbooks/reindex-cutover.md](../runbooks/reindex-cutover.md) is the runbook.
- **Chapter 26, security:** `src/SmartDocs.Security/` for `IngestSanitizer`,
  `TenantGuard`, `OutputRedactor`, `PromptShieldDetector`, `RateLimiter` and the
  hash-chained `AuditLog`; `tests/SmartDocs.SecurityTests/RedTeamSuite.cs` for the
  red-team cases.
- **Chapter 27, governance:** `src/SmartDocs.Operations/Compliance/` for
  `CitationAuditor`, `ConsentRegistry`, `ModelCardGenerator`,
  `ProductionFaithfulnessSampler` and the erasure types (`ISubjectDataInventory`,
  `IErasureStore`, `ErasureReceipt`, `GenerationAwareErasureStore`).
- **Chapter 28, failure labs:** the `FailureLabs` sample and
  `tests/SmartDocs.FailureLabs.Tests`, which pin each broken and fixed variant.

## Part VII, Capstone Project

- **Chapter 29, capstone:** `src/SmartDocs.Api/Composition/` for the named
  compositions; `deploy/` for the Bicep templates;
  `.github/workflows/deploy-prod.yml` for the pipeline; [preflight.md](../preflight.md)
  and [runbooks/](../runbooks/) for operations; `tools/SmartDocs.SmokeTest` and
  `tools/SmartDocs.LoadTest` for post-deploy checks.
  [production-readiness.md](../production-readiness.md) lists what the
  repository proves and the known gaps.
