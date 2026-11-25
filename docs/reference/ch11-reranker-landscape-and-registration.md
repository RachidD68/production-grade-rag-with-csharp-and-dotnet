# Reranker landscape and `AddSmartDocsReranking` registration

Companion reference for the book chapter *Reranking and Evidence Selection*. The chapter keeps
the decision (which reranker, and whether to rerank at all), the failure modes (blurring
candidate recall with rank quality, sending unauthorized text to a hosted reranker) and the
measurement (`samples/RerankingEval`). This page keeps the catalog and the registration detail.

## The reranker landscape (dated snapshot)

Model names in this space move every few months. Each entry below was checked against the
vendor's own page on 2026-11-25; re-check before you pick.

- **Cohere Rerank** (hosted, multilingual). Source: <https://docs.cohere.com/docs/rerank>.
  Listed models and context lengths: `rerank-v5.0-pro` and `rerank-v5.0-fast` (32K, query and
  document combined), `rerank-v4.0-pro` and `rerank-v4.0-fast` (32K), `rerank-v3.5`,
  `rerank-english-v3.0` and `rerank-multilingual-v3.0` (4K). The page marked none of them
  deprecated. SmartDocs defaults to `rerank-v3.5` and makes the model id configurable
  (`CohereRerankerOptions`); `relevance_score` is calibrated per model, so a model change means
  re-running the eval and re-tuning any floor.
- **Voyage rerankers** (hosted). Source: <https://docs.voyageai.com/docs/reranker>. Current:
  `rerank-3` and `rerank-3-lite` (32,000 tokens). Legacy but still served: `rerank-2.5`,
  `rerank-2.5-lite`, `rerank-2`, `rerank-2-lite`, `rerank-1`, `rerank-lite-1`. SmartDocs ships
  no Voyage adapter.
- **BGE-reranker-v2-m3** (open weights, BAAI, multilingual cross-encoder that exports to ONNX).
  Source: <https://huggingface.co/BAAI/bge-reranker-v2-m3>. The model card's Transformers
  example truncates pairs at `max_length=512`; it states no larger window, so this page no
  longer quotes one. SmartDocs ships it as its self-hosted reranker
  (`src/SmartDocs.Reranking.Onnx`), truncating each pair at `maxLength` (default 512).
- **Qwen3-Reranker (0.6B / 4B / 8B)** (open weights; paper dated June 5, 2025; 32K context).
  Source: <https://huggingface.co/Qwen/Qwen3-Reranker-0.6B>. It scores relevance through the
  language-model head (the probability of a "yes" token), not a pair classifier, so the
  SmartDocs BGE adapter cannot run it; it needs a second `ICrossEncoderModel` implementation.
- **Listwise LLM rerankers**: read the whole candidate list in one prompt and return a
  permutation. One long prompt per query, and the output must be validated (a model can drop or
  repeat an index).
- **Instruction-following rerankers**: accept a natural-language instruction next to the query.
  `CohereReranker` sends only the query and the candidate texts; adding an instruction is your
  own reranker, measured on your own eval. An instruction steers relevance; it is never access
  control.

### Public benchmark the chapter cites

Anthropic, "Introducing Contextual Retrieval", September 19, 2024
(<https://www.anthropic.com/news/contextual-retrieval>): top-20-chunk retrieval failure rate
5.7% baseline, 3.7% with contextual embeddings (-35%), 2.9% adding contextual BM25 (-49%), 1.9%
adding a reranker (-67%). Their benchmarks, not SmartDocs data.

## Which rerankers send text out of the process

| Reranker | `Implementation` | `IExternalReranker`? | Guarded by `AuthorizingReranker`? |
|---|---|---|---|
| `NoOpReranker` | `no-op` | no | no (A/B control arm) |
| `LlmRerank` | `llm-as-judge` | yes (the chat model is usually hosted) | yes, when a guard is composed |
| `CohereReranker` | `cohere-{model}` | yes | yes, when a guard is composed |
| `OnnxCrossEncoderReranker` | `onnx-cross-encoder({ModelId})` | no (in process) | no |

`tests/SmartDocs.UnitTests/Reranking/RerankerStampPreservationTests.cs` asserts, for no-op, llm,
cohere, onnx and the authorizing wrapper, that the identity and authorization stamps a chunk
carries survive the rerank.

## `AddSmartDocsReranking`

`src/SmartDocs.Reranking/DependencyInjection/ServiceCollectionExtensions.cs` reads the
`SmartDocs:Reranking` section (`RerankingOptions`: `Mode` default `none`, `CandidateCount`
default 20, `MinScore` default 0, which means off), resolves the `IReranker` from `Mode`, and
decorates whatever `IRetriever` is registered (Scrutor `Decorate`):

```csharp
// from src/SmartDocs.Reranking/DependencyInjection/ServiceCollectionExtensions.cs
services.AddSingleton<IReranker>(sp =>
{
    // ... read Mode from SmartDocsOptions.Reranking
    return mode switch
    {
        "none" => sp.GetRequiredService<NoOpReranker>(),
        "llm" => sp.GetRequiredService<LlmRerank>(),
        "cohere" => BuildCohereReranker(sp),
        "onnx" => BuildOnnxReranker(sp),
        _ => throw new InvalidOperationException($"Unknown reranking mode: {mode}"),
    };
});

services.Decorate<IRetriever>((inner, sp) =>
{
    if (inner is RerankingMiddleware)
    {
        // Already decorated by an earlier call: never rerank twice.
        return inner;
    }

    // ... new RerankingMiddleware(inner, reranker, CandidateCount, MinScore, accessor, guard)
});
```

- The middleware picks up an `IDisclosureGuard` if the container has one; with a guard, any
  `IExternalReranker` is wrapped in `AuthorizingReranker`.
- Calling it twice never reranks twice (the `is RerankingMiddleware` check).
- The `cohere` reranker is built from the named `HttpClient` `"cohere"`; the key comes from the
  `COHERE_API_KEY` environment variable. Attach a timeout and a resilience handler in your host.
  SmartDocs ships no fallback reranker (a fallback decorator is the chapter's intermediate
  exercise).

### In the SmartDocs API host

- The host binds `SmartDocsOptions`; if the section is unbound, `Mode` falls back to `none`.
- It refuses `onnx` at startup: the API does not reference the `SmartDocs.Reranking.Onnx`
  adapter (`src/SmartDocs.Api/Composition/ApiCompositionExtensions.cs`).
- `appsettings.json` ships `Mode` = `none`. With `llm`, the integration test
  `tests/SmartDocs.IntegrationTests/Api/AskEndpointCompositionTests.cs` asserts the strategy
  `dense+rerank(llm-as-judge)`.
- The request-time flag `Features:reranking.enabled` (`ApiCompositionExtensions.RerankingFlag`)
  serves plain dense results when false. Flags are read from `IConfiguration`; Azure App
  Configuration is provisioned but not wired, so changing the flag in a deployment is an
  app-setting change (see `docs/production-readiness.md`).
