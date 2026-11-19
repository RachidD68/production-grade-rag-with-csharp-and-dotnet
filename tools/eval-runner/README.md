# eval-runner

The offline eval gate for SmartDocs (Chapter 20). It runs the fixed 12-case
SmartDocs HR gold set (`EvalCorpus.cs`: 12 single-chunk documents, one gold
document per case, each case with a stable id) and reports two things:

1. **Reference-answer support (harness check).** Retrieve, then grade the
   hand-written reference answer against the retrieved passages with the
   word-overlap judge. No generation happens; the number tracks retrieval
   coverage, not answer quality.
2. **Real answers.** Question → retrieval → prompt → generation through
   `SmartDocs.Generation.RagPipeline`, then grade the *generated* answer
   against the sources the pipeline used. Reports the answer rate (empty
   answers, refusals and errors are unanswered), faithfulness (unanswered = 0,
   plus the mean over answered cases), reference correctness, and whether the
   answer cites a gold document.

**Reference correctness** compares each generated answer with the case's
reference answer (`SmartDocs.Evaluation.ReferenceCorrectness`, deterministic,
no model): token F1 after normalization (lower case, punctuation, articles and
`[Source N]` markers removed, every number rewritten to one canonical token so
`$1,500` and `fifteen hundred dollars` agree), and a number check that scores
the case 0 when the answer states a number that contradicts the number the
reference gives for the same thing (`thirty days` against `twenty days`). The
word-overlap faithfulness judge cannot see such a swap; this check can. The
per-case table marks a contradiction `WRONG` and the gate output prints it.

Retrieval metrics are document level: K counts chunk slots and each gold
document is credited once, at its first slot (`RetrievalEvaluator`).

## Commands

```bash
# Report only
dotnet run --project tools/eval-runner -c Release

# The gate CI runs on every pull request (offline generator and judge)
dotnet run --project tools/eval-runner -c Release -- --gate

# Re-record the committed baseline after an intended change; review the diff
# of eval-baseline.json and commit it with the change
dotnet run --project tools/eval-runner -c Release -- --write-baseline eval-baseline.json

# Per-case answers, sources and verdicts as JSON
dotnet run --project tools/eval-runner -c Release -- --report eval-report.json

# A real model (SmartDocs:Llm from SmartDocs__Llm__* environment variables or
# --config file.json), with its own baseline
dotnet run --project tools/eval-runner -c Release -- --generator configured --judge configured \
  --baseline eval-baseline.configured.json --bootstrap-baseline
```

## Gate rules

The baseline (schema version 3) is keyed by case id and records the generator, judge, K and a
SHA-256 fingerprint of the corpus and gold set. The gate **fails closed**
(exit 2) when the baseline is missing (unless `--bootstrap-baseline` is
passed), malformed, recorded under another identity, or holds different case
ids. It **blocks** (exit 1) when:

- the paired bootstrap CI of the per-case faithfulness delta, or of the
  per-case reference-correctness delta, lies below zero;
- McNemar's test on retrieval-hit flips, or on answered/unanswered flips, is
  significant with more regressions than fixes;
- a drop exceeds its tolerance: `--max-hit-rate-drop` (default 0.02),
  `--max-faithfulness-drop` (0.03), `--max-correctness-drop` (0.03),
  `--max-answer-rate-drop` (0).

`--recall-threshold` and `--faithfulness-threshold` are deprecated aliases of
the first two (the old name compared hit-rate, not recall).

The offline generator is a deterministic extractive fake and the offline judge
measures word overlap, so a wrong number in an answer can still score as
faithful; the reference-correctness check is what catches it (the test
`Answers_that_state_the_wrong_number_block_the_gate` proves the gate blocks). They make CI reproducible with no key; they are not a quality
benchmark. Use `--generator configured --judge configured` for a model run.
