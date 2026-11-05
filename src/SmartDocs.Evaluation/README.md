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

## License

MIT © Rachid Dahir
