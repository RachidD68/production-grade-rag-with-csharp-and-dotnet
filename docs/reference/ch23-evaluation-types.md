# Chapter 23 reference: SmartDocs evaluation types and sources

Companion to *Evaluation and Release Decisions* (Chapter 23 of the second edition).
The chapter teaches the decisions; this page keeps the type-level detail and the
listings that moved out of it. Every listing is an excerpt of the file named in
its header.

## Changing the relevance unit

`RetrievalEvaluator` credits each relevant key once, at its first slot, and builds
the ideal DCG from the number of relevant keys. The key is the document id by
default.

- Pass a `relevanceKey` of `hit => hit.Chunk.ChunkId`, with chunk ids in the gold
  labels, and the evaluator scores passages.
- For section-level relevance, `PassageMetrics` with
  `PassageQrel(DocumentId, SectionPath)` credits a chunk only when both document
  and section path match. Chapter 6 (Chunking and Contextual Retrieval) uses it for the
  contextual-retrieval ladder.

The labels and the key must name the same unit; mixing them is what produced the
impossible nDCG of 1.63 the chapter describes.

## Unanswered answers

```csharp
// from src/SmartDocs.Evaluation/GenerationEvaluator.cs
public sealed record FaithfulnessAssessment(
    string Query,
    string Answer,
    // ...
{
    // ...
    public bool IsAnswered { get; init; } = true;
}
// ...
if (string.IsNullOrWhiteSpace(answer))
{
    return new FaithfulnessAssessment(query, answer, 0, 0, 0, 0.0) { IsAnswered = false };
}
```

## Gold items

```csharp
// from src/SmartDocs.Evaluation/RetrievalEvaluator.cs
public sealed record GoldenItem(
    string Query,
    IReadOnlySet<string> ExpectedDocumentIds,
    string? ReferenceAnswer = null);
```

## Statistical tools (`StatisticalSignificance`)

- `WilsonInterval(successes, total)` returns a `ConfidenceInterval` for a
  proportion that stays inside [0, 1] and behaves at small n.
- `BootstrapMean(scores, seed)` resamples per-case scores to put an interval
  around a mean. The eval runner seeds it with 20260622.
- `PairedBootstrapDelta(baseline, candidate, seed)` returns a `DeltaVerdict` with
  the interval on the mean per-case delta.
- `McNemar(baselinePass, candidatePass)` tests pass/fail flips, counting only
  discordant pairs.

```csharp
// from src/SmartDocs.Evaluation/StatisticalSignificance.cs
public readonly record struct DeltaVerdict(double Delta, ConfidenceInterval Interval, bool IsSignificant)
{
    // ...
    public bool IsSignificantRegression => IsSignificant && Interval.Upper < 0;
}
```

## The agent-as-judge wiring

```csharp
// from samples/MeaiEvaluation/AgentJudge.cs
// ...
public AgentJudge(AIAgent agent)
{
    ArgumentNullException.ThrowIfNull(agent);
    Agent = agent;
    Evaluator = new GenerationEvaluator(agent.AsIChatClient()) { RejectUnparsableVerdicts = true };
}
```

With no session, every claim is graded on its own prompt and no case sees
another's claims. `AsIChatClient()` is marked `[Experimental("MAAI001")]`;
suppress it in one scoped pragma.

## MAF ground-truth checks

```csharp
// from samples/GroundTruthEval/Program.cs
// ...
    items.Add(new EvalItem(query: question, response: run.Text ?? string.Empty)
    {
        ExpectedOutput = expected,
    });
// ...

var expectedSubstring = FunctionEvaluator.Create(
    "expected_substring",
    (string response, string? expectedOutput) =>
        expectedOutput is not null &&
        response.Contains(expectedOutput, StringComparison.OrdinalIgnoreCase));

var nonEmpty = EvalChecks.NonEmpty();

var evaluator = new LocalEvaluator(expectedSubstring, nonEmpty);
// ... EvaluateAsync(items, evalName) returns the AgentEvaluationResults
```

`LocalEvaluator` replaces a hand-rolled run-test-count loop, which the sample
keeps as an aside to show the two agree.

## Safety evaluators

```csharp
// from samples/SafetyEval/Program.cs (runs only when AZURE_AI_FOUNDRY_ENDPOINT is set)
TokenCredential credential = new Azure.Identity.DefaultAzureCredential();
var serviceConfiguration = new ContentSafetyServiceConfiguration(credential, endpoint);

var harm = new ContentHarmEvaluator();
var protectedMaterial = new ProtectedMaterialEvaluator();

var safetyConfiguration = serviceConfiguration.ToChatConfiguration(new HardenedChatClient());
// ...
foreach (var evaluator in new IEvaluator[] { harm, protectedMaterial })
{
    var safetyResult = await evaluator.EvaluateAsync(messages, response, safetyConfiguration);
    // ... print each metric's Rating and Failed flag
}
```

## Judge-agreement sources

- The Judge's Verdict study (arXiv 2510.09738) compares 54 LLM judges against
  human labels and argues for Cohen's kappa over correlation.
- Published RAG-triad judges report kappa of roughly 0.54 to 0.64.
- A 2025 legal-RAG study (arXiv 2509.12382) recommends Gwet's AC1/AC2 because
  kappa can fall on a skewed pass/fail split even for a good judge.

## Latency and cost per case

Every `EvalCaseRecord` carries the case's latency. Record, per case:

- p50 / p95 / p99 end-to-end latency, failures and abstentions included;
- per-query LLM token cost: input plus output tokens times pricing, summed across
  rewriter, router, generator, and the judge when one runs;
- per-query infrastructure cost: vector store reads, reranker calls and MCP tool
  calls, recorded as middleware around the underlying clients.

## Online evaluation

Shadow traffic mirrors real queries to a candidate pipeline without showing its
answers; A/B testing splits live traffic; interleaving merges two retrievers'
results and attributes clicks, needing far less traffic than A/B.

## RAGAS and DeepEval from .NET (moved from the chapter, 2026-11-25)

RAGAS (Retrieval-Augmented Generation Assessment) is the most-cited open
evaluation framework and the reference implementation of the RAG metrics the
chapter computes natively. It is Python only; there is no first-party .NET port.
RAGAS's `context_precision` and `context_recall` map onto Precision@K and
Recall@K. Shell out to the real library (for example through `ProcessStartInfo`)
only when you must match a published RAGAS benchmark, and pin its version and
judge configuration beside the numbers.

DeepEval (Confident AI), also Python-first, leans toward pytest-style
assertions. The Microsoft Agent Framework's `EvalChecks` and
`FunctionEvaluator.Create(...)` give the same shape in .NET. A workable split:
Microsoft.Extensions.AI.Evaluation for scored metrics, the framework's native
checks for regression assertions, Python RAGAS only when paper parity is the goal.

## Agent-level evaluators

Once retrieval is a tool the model chooses to call, an answer can be grounded in
the wrong search. The Quality package's `[Experimental]`
`IntentResolutionEvaluator`, `TaskAdherenceEvaluator` and
`ToolCallAccuracyEvaluator` score the agent's choices given its tool definitions.
