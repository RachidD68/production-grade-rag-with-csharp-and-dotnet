# SmartDocs.Evaluation

Evaluation for the **SmartDocs** RAG stack — the companion library to
*Production-Grade RAG with C# and .NET*.

Offline and online quality measurement: retrieval metrics, groundedness/faithfulness
judges, and ground-truth scoring used to track answer quality and catch regressions
before they ship.

## Install

```bash
dotnet add package SmartDocs.Evaluation
```

## Metric conventions

- `RetrievalEvaluator` scores at **document level** by default: K counts
  retrieved chunk slots, and recall, precision, MRR and nDCG all credit each
  relevant document once, at its first slot, so nDCG stays in [0, 1]. Queries
  with no relevant document are excluded from the averages and counted in
  `RetrievalMetrics.UnscoredQueries`, reported separately. Pass another
  relevance key (for example the chunk id) for other units, or use
  `Runs.PassageMetrics` for section-level qrels (`PassageQrel(DocumentId, SectionPath)`).
- `GenerationEvaluator` scores an empty or whitespace answer as unanswered
  (`IsAnswered = false`, faithfulness 0). Report `GenerationEvaluator.AnswerRate`
  next to the faithfulness mean. Set `RejectUnparsableVerdicts` to turn a
  verdict that is not one of the three labels into a `FormatException`
  instead of half credit.
- `ReferenceCorrectness` compares an answer with a reference answer, offline:
  token F1 after normalization (numbers in digits or words share one token),
  plus a number-consistency check that scores 0 when the answer states a
  quantity that contradicts the reference ("thirty days" against "twenty
  days"). Faithfulness measures support by the sources; correctness measures
  agreement with the expected answer. Report both.

## Evaluation runs (`SmartDocs.Evaluation.Runs`, schema 4)

- A run is an `EvalRunRecord`: an `EvalRunIdentity` (gold set name and hash,
  corpus fingerprint, K, generator, judge, composition, index generation,
  prompt template version) and one `EvalCaseRecord` per case, with its
  `AnswerKind`, its `CaseOutcome` (`Pass`, `Fail`, `Unscored`, `JudgeError`,
  from `CaseOutcomeClassifier`), the schema 3 scores (0 when unanswered) and the
  `EvidenceIdentity` of every source placed in the prompt.
- `IEvalResultRecorder` receives the run as it happens.
  `JsonlEvalResultRecorder` writes it as JSON Lines (line 1 =
  `{ schemaVersion, identity }`, then one case per line, flushed);
  `JsonlEvalRunReader` reads it back and refuses a torn line. `EvalRunJson` is
  the indented form used by a committed baseline. Any schema other than 4 is
  refused.
- `PairedComparer.Compare(baseline, candidate)` pairs cases by id and computes
  McNemar on hit, answered and pass flips, the absolute drops, and paired bootstrap
  deltas over the cases scored in both runs. `PairedGate.Evaluate` refuses
  (exit 2) an identity mismatch, a case present in one run only, or a judge
  error in the candidate, and blocks (exit 1) on any regression rule, with the
  default `GateThresholds`.

## License

MIT © Rachid Dahir
