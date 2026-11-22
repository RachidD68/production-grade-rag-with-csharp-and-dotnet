# Chapter 23 reference: the Microsoft.Extensions.AI.Evaluation catalog

Companion to *Evaluation and Release Decisions* (Chapter 23 of the second edition).
The chapter keeps the decision (which metric to gate on, and why); this page keeps
the type-level detail that moved out of it. Package versions are the ones pinned
in `Directory.Packages.props`.

## Quality evaluators by chapter metric

All live in `Microsoft.Extensions.AI.Evaluation.Quality`.

| Chapter metric | Quality evaluator | What it measures |
|---|---|---|
| Retrieval quality | `RetrievalEvaluator` | Judges whether the retrieved context is relevant to the query, with no ground-truth labels. Pair with `RetrievalEvaluatorContext(chunks)`. |
| Faithfulness / groundedness | `GroundednessEvaluator` | Is every claim anchored in the supplied context? Pair with `GroundednessEvaluatorContext(groundingContext)`. |
| Answer relevance | `RelevanceEvaluator` | Does the answer address the question? Needs no extra context: query plus response is enough. |
| Answer completeness | `CompletenessEvaluator` | Does the answer cover everything an expected or reference answer would? |
| Ground-truth equivalence | `EquivalenceEvaluator` | Is the answer semantically equivalent to a reference answer? |
| Run a set together | `CompositeEvaluator` | Wraps several `IEvaluator` instances and runs them over the same (messages, response) pair in one pass. |

Citation accuracy has no first-party evaluator, because it depends on your
citation format: write it as a custom `IEvaluator` and add it to the same
`CompositeEvaluator`.

## Calling an evaluator and reading a score

Every Quality evaluator exposes
`EvaluateAsync(messages, modelResponse, chatConfiguration, additionalContext, ct)`
returning an `EvaluationResult`. The judge is supplied once via
`ChatConfiguration(IChatClient)`. Read each score with
`result.Get<NumericMetric>(name)`: `Value` is 1 to 5, and `Interpretation`
carries an `EvaluationRating` plus a `Failed` flag.

How an unparsable or out-of-range judge reply is interpreted is a library
default and can change between releases. Treat a missing or inconclusive metric
as a judge error in your own code, and re-record the baseline after every
evaluation-package upgrade (SmartDocs' `GenerationEvaluator` does this with
`RejectUnparsableVerdicts`).

## Sibling packages

- **Microsoft.Extensions.AI.Evaluation.NLP**: deterministic `BLEUEvaluator`,
  `GLEUEvaluator` and `F1Evaluator`. No model call, no key, no cost: the cheap
  first-pass filter before you spend judge tokens. Still in preview.
- **Microsoft.Extensions.AI.Evaluation.Safety**: content-harm and
  protected-material evaluators backed by the Microsoft Foundry content-safety
  service, also in preview (see `samples/SafetyEval`).
- **Microsoft.Extensions.AI.Evaluation.Reporting**: response caching, result
  storage and HTML reports. The cache is the first-party cost lever: a judged
  answer is replayed on the next run instead of re-billed, and the `dotnet aieval`
  tool turns stored results into a report. SmartDocs does not reference it; its
  eval-runner gates against its own `eval-baseline.json`.

## RAGAS notes

RAGAS is Python only; there is no first-party .NET port and no Ragas.NET on
NuGet. Its 0.4 line (0.4.3 in January 2026) deprecated the legacy metric
classes, so older scripts need updating. RAGAS's `context_precision` and
`context_recall` map onto Precision@K and Recall@K as computed by
`SmartDocs.Evaluation.RetrievalEvaluator`. When you shell out to it for paper
parity (via `ProcessStartInfo`, or by exchanging JSONL), pin the RAGAS version and
the judge configuration alongside the numbers.

## MAF ground-truth evaluation types

Used by `samples/GroundTruthEval`:

- `EvalItem` carries a query, the response and an optional `ExpectedOutput`.
- `FunctionEvaluator.Create` wraps a predicate as a check; its
  `(response, expectedOutput)` overload receives the item's `ExpectedOutput`.
- `EvalChecks` ships ready-made checks such as `NonEmpty()` and `KeywordCheck(...)`.
- `LocalEvaluator` runs the checks offline and returns an `AgentEvaluationResults`
  with `Passed`, `Failed`, `Total` and `AllPassed`.
