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
  `RetrievalMetrics.ExcludedQueryCount`. Pass another relevance key (for
  example the chunk id) for passage-level labels.
- `GenerationEvaluator` scores an empty or whitespace answer as unanswered
  (`IsAnswered = false`, faithfulness 0). Report `GenerationEvaluator.AnswerRate`
  next to the faithfulness mean.
- `ReferenceCorrectness` compares an answer with a reference answer, offline:
  token F1 after normalization (numbers in digits or words share one token),
  plus a number-consistency check that scores 0 when the answer states a
  quantity that contradicts the reference ("thirty days" against "twenty
  days"). Faithfulness measures support by the sources; correctness measures
  agreement with the expected answer. Report both.

## License

MIT © Rachid Dahir
