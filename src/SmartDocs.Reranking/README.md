# SmartDocs.Reranking

Reranking layer for the **SmartDocs** RAG stack — the companion library to
*Production-Grade RAG with C# and .NET*.

The `IReranker` abstraction, a no-op control, an LLM reranker, and the Scrutor-based
reranking middleware that transparently decorates an `IRetriever` so reranking is
invisible to the rest of the pipeline.

Heavier rerankers ship as separate, opt-in packages:

- `SmartDocs.Reranking.Onnx` — self-hosted ONNX cross-encoder (bge-reranker-v2-m3)
- `SmartDocs.Reranking.Cohere` — Cohere Rerank API adapter

## Contract

- **Authorize before reranking.** A hosted reranker (Cohere, an LLM judge) receives
  every candidate text. Apply the caller's security filter in the store, as a
  pre-filter, before candidates reach `IReranker`.
- **Rerank once.** `AddSmartDocsReranking()` decorates `IRetriever` with
  `RerankingMiddleware`. A component that calls `IReranker` itself must not also
  read the decorated `IRetriever`. Calling `AddSmartDocsReranking()` twice does not
  stack a second middleware.

## Cohere model id

The model id defaults to `rerank-v3.5` and comes from `CohereRerankerOptions`:

```csharp
services.Configure<CohereRerankerOptions>(configuration.GetSection("SmartDocs:Reranking:Cohere"));
```

Cohere relevance scores are calibrated per model. Scores from different model ids
or versions are not comparable: after a model change, re-run the reranking eval and
re-tune `Reranking:MinScore`. `CohereReranker.Implementation` includes the model id.

## Install

```bash
dotnet add package SmartDocs.Reranking
```

## License

MIT © Rachid Dahir
