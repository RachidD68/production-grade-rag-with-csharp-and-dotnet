# Routing and conversational retrieval: router constants, failure strings, metrics and model routing

Companion reference for the book chapter *Routing and Conversational Retrieval*. The chapter keeps
the decision (a cheap-to-expensive cascade, a rewriter that may ask instead of guess), the failure
modes (substring misroutes, invented rewrites, cost inferred from a strategy name) and the
measurement (the `Escalated` flag and the routing metrics). This page keeps the member-level
detail it points to. All routers live in `src/SmartDocs.Routing/Routers.cs`.

## Router constants

| Router | Strategy string | Constant | Value |
|---|---|---|---|
| `RuleBasedRouter` | `rule-based` | Confidence per keyword hit, capped at 1.0 | 0.25 |
| `LlmClassifierRouter` | `llm-classifier` | Model confidence clamped to | 0 to 1 |
| `SemanticRouter` | `semantic-embedding` | Similarity floor (`similarityThreshold`) | 0.35 |
| `MultiSourceRouter` | `multi({rule}+{fallback})` | `ConfidenceThreshold` | 0.5 |
| `ConversationalQueryRewriter` | n/a | `maxHistoryTurns` | 8 |

`SemanticRouter` embeds its exemplars once through a `Lazy<Task<...>>` created with
`LazyThreadSafetyMode.ExecutionAndPublication`, so concurrent first callers share one embedding
pass. Its constructor accepts your own exemplar dictionary; with none it uses `DefaultExemplars`
(four phrases per silo).

## Keyword tables of `RuleBasedRouter`

Matching is `lower.Contains(keyword)` on the lower-cased query, so fragments match
(`contract` inside `contractors`).

| Silo | Keywords |
|---|---|
| `hr-policies` | policy, leave, vacation, sick, remote, parental, salary, probation, onboarding |
| `technical-docs` | api, endpoint, deploy, service, runbook, adr, architecture, rate limit |
| `financial-reports` | revenue, q1, q2, q3, q4, budget, forecast, fiscal, operating margin |
| `legal-contracts` | contract, nda, sow, clause, terminate, termination, agreement, license |
| `product-catalog` | pricing, tier, feature, starter, team, business, enterprise, specification |
| `release-notes-tickets` | release notes, release, ticket, regression, hotfix, support ticket |

`RuleBasedRouter.KnownSilos` exposes the six keys; `LlmClassifierRouter` drops any silo outside it.

## `Reasoning` strings that name a failure

| String | Router | Silos | Confidence | `Escalated` |
|---|---|---|---|---|
| `no keyword overlap` | `RuleBasedRouter` | empty | 0 | false |
| `no valid silos` | `LlmClassifierRouter` | empty | 0 | true |
| `failed to parse LLM response` | `LlmClassifierRouter` | empty | 0 | true |
| `no exemplars configured` | `SemanticRouter` | empty | 0 | false |

Counting decisions by strategy and `Reasoning` category gives a per-route error rate without new
router code.

## Metrics

`RoutingMetrics` (`src/SmartDocs.Routing/RoutingMetrics.cs`) registers three instruments on the
meter `SmartDocs.Routing` (`RoutingMetrics.MeterName`); the `InstrumentedRouter` decorator in the
same file records them on every decision and passes the decision through unchanged.

| Instrument | Kind | Unit | Tags |
|---|---|---|---|
| `smartdocs.routing.routes` | counter | `{route}` | silo, strategy |
| `smartdocs.routing.confidence` | histogram | `{score}` | strategy |
| `smartdocs.routing.llm_escalations` | counter | `{escalation}` | strategy; incremented when `RoutingDecision.Escalated` is true |

## Model routing in Microsoft.Extensions.AI and the Agent Framework

These route between chat models, not between silos, and compose with `IQueryRouter`: pick the
silo first, then the generator. All are experimental.

| Type | Package | Diagnostic | What it does |
|---|---|---|---|
| `RoutingChatClient` | Microsoft.Extensions.AI | `MEAI001` | Abstract base that picks an inner `IChatClient` per request. |
| `SemanticRoutingChatClient` | Microsoft.Extensions.AI | `MEAI001` | Embeds the last user message and forwards to the client whose example utterances score best, or to a default client. |
| `OrderedFailoverChatClient` | Microsoft.Extensions.AI | `MEAI001` | Advances to the next client when an invocation fails before any streaming output reached the caller. |
| `RoutePersistingRoutingChatClient` | Microsoft.Agents.AI | `MAAI001` | Stores the active route in the `AgentSession`, so a conversation does not hop between models mid-thread. |

The versions are the ones pinned in `Directory.Packages.props`.

## `LlmClassifierRouter.RouteAsync` return paths

Moved from the book chapter on 2026-11-25. Every return path sets `Escalated: true`, failures
included, because a parse failure still cost a model call.

```csharp
// from src/SmartDocs.Routing/Routers.cs (LlmClassifierRouter.RouteAsync)
var parsed = JsonSerializer.Deserialize<SemanticDecision>(json) ?? new SemanticDecision();
var validSilos = (parsed.Silos ?? Array.Empty<string>())
    .Where(KnownSilos.Contains).Distinct(StringComparer.Ordinal).ToArray();
if (validSilos.Length == 0)
{
    return new RoutingDecision(Array.Empty<string>(), 0, "no valid silos", Strategy, Escalated: true);
}
return new RoutingDecision(validSilos, Math.Clamp(parsed.Confidence, 0.0, 1.0),
    parsed.Reasoning ?? string.Empty, Strategy, Escalated: true);
// catch (JsonException): empty silos, confidence 0, "failed to parse LLM response", Escalated: true
```

## The `InstrumentedRouter` test

`tests/SmartDocs.UnitTests/Routing/RouterTests.cs` wraps a `RuleBasedRouter` in
`InstrumentedRouter`, enables the `RoutingMetrics.MeterName` instruments on a `MeterListener`, and
asserts that one `RouteAsync` call records `smartdocs.routing.confidence` and
`smartdocs.routing.routes`. In a host, subscribe the OpenTelemetry metrics SDK to the same meter.
The cascade's two paths are pinned by `MultiSourceRouter_short_circuits_when_rule_based_is_confident`
and `MultiSourceRouter_falls_back_to_llm_classifier_on_low_rule_confidence`.

The model-routing types above were checked on 2026-11-25 against the XML documentation of the
pinned packages (Microsoft.Extensions.AI 10.11.1, Microsoft.Agents.AI 1.28.0).
