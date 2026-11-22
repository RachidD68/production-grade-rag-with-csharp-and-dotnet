# Reranker landscape and `AddSmartDocsReranking` registration

Companion reference for the book chapter *Reranking and Evidence Selection*. The chapter keeps
the decision (which reranker, and whether to rerank at all), the failure modes (blurring
candidate recall with rank quality, sending unauthorized text to a hosted reranker) and the
measurement (`samples/RerankingEval`). This page keeps the catalog and the registration detail.

## The reranker landscape (dated snapshot)

Model names in this space move every few months. This list is a snapshot from vendor model pages
checked in November 2026; re-check before you pick.

- **Cohere Rerank** — hosted and multilingual: `rerank-v3.5` (a 4,096-token document window),
  Rerank 4 (`rerank-v4.0-pro`, `rerank-v4.0-fast`) and Rerank 5 (`rerank-v5.0-pro`,
  `rerank-v5.0-fast`), both with a 32K window. SmartDocs defaults to `rerank-v3.5` and makes the
  model id configurable (`CohereRerankerOptions`).
- **Voyage rerankers** — hosted and strong on technical and legal text; current models are
  `rerank-3` and `rerank-3-lite`.
- **BGE-reranker-v2-m3** — open weights (BAAI), multilingual, a classic cross-encoder that
  exports cleanly to ONNX. SmartDocs ships it as its self-hosted reranker
  (`src/SmartDocs.Reranking.Onnx`). The model handles 8,192 tokens, but the SmartDocs adapter
  truncates each pair at `maxLength` (default 512).
- **Qwen3-Reranker (0.6B / 4B / 8B)** — open weights (2025). It scores relevance through a
  language-model head, not an XLM-RoBERTa pair classifier, so the SmartDocs BGE adapter cannot
  run it; it needs a second `ICrossEncoderModel` implementation.
- **Listwise LLM rerankers** — read the whole candidate list in one prompt and return a
  permutation. One long prompt per query, and the output must be validated (a model can drop or
  repeat an index).
- **Instruction-following rerankers** — accept a natural-language instruction next to the query.
  `CohereReranker` sends only the query and the candidate texts; adding an instruction is your
  own reranker, measured on your own eval. An instruction steers relevance; it is never access
  control.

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
