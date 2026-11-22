# eval-runner

The offline eval gate for SmartDocs (Chapter 23). It runs the SmartDocs HR
gold set over a fixed corpus of 19 single-chunk HR policy documents
(`EvalCorpus.cs`) and reports two things.

The gold set is data, not code: `data/eval-sets/smartdocs-hr.jsonl` holds one
case per line (`id`, `question`, `relevantDocumentIds`, `referenceAnswer`,
`tags`): 40 cases, 36 answerable from the corpus and 4 tagged `unanswerable`
(empty `relevantDocumentIds`), where the right behavior is to abstain.
`smartdocs-hr.manifest.json` pins it: case count, SHA-256 of the `.jsonl`
(line endings normalized to LF), the corpus fingerprint and K. The runner
refuses to run (exit 2) when the file, the corpus or K no longer match the
manifest, when two cases share an id, or when a case names an unknown
document. After a deliberate change to the set, re-pin it and re-record the
baseline, and review both diffs:

```bash
dotnet run --project tools/eval-runner -c Release -- --write-manifest --eval-set data/eval-sets/smartdocs-hr.jsonl
dotnet run --project tools/eval-runner -c Release -- --write-baseline eval-baseline.json
```

The runner reports:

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

Two numbers are compared when the words after them share a word; when that
word is only a unit (`day`, `week`, `dollar`...), their clauses must share
another content word too, so "submit the form within 3 days" is not held
against "twenty paid vacation days". "One" used as a pronoun ("no one", "one
of") is not read as a number. The check is a heuristic with a known false
negative: an answer number is cleared by any comparable reference number with
the same value, even one the reference states about something else ("you get
thirty days" passes against "twenty paid vacation days; up to thirty days total
with carry-over"). It catches a quantity the reference never states, not every
misattributed one; a model-graded equivalence check (`--judge configured`) is
the stronger test.

Hit-rate, answer rate, faithfulness and reference support are computed over
the answerable cases. Correctness covers every case: abstaining on an
unanswerable case scores 1, answering it scores 0, and the gate blocks a
regression on it like any other correctness drop.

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

# The run record as JSON Lines, written while the run happens (schema 4)
dotnet run --project tools/eval-runner -c Release -- --record eval-run.jsonl

# A real model (SmartDocs:Llm from SmartDocs__Llm__* environment variables or
# --config file.json), with its own baseline
dotnet run --project tools/eval-runner -c Release -- --generator configured --judge configured \
  --baseline eval-baseline.configured.json --bootstrap-baseline

# A real model graded by a DIFFERENT model, with the absolute release floor
# (local Ollama; see "Release floor" below and docs/qualification/real-model-eval.md)
ollama create smartdocs-eval-gen -f tools/eval-runner/ollama/generator.Modelfile
ollama create smartdocs-eval-judge -f tools/eval-runner/ollama/judge.Modelfile
dotnet run --project tools/eval-runner -c Release -- \
  --generator configured --config tools/eval-runner/eval.ollama.json \
  --judge configured --judge-config tools/eval-runner/eval.ollama-judge.json \
  --min-pass-rate 0.75 --min-correctness 0.70
```

## Outcomes and the run record

The run model lives in the library (`SmartDocs.Evaluation.Runs`); the runner is
a thin CLI over it. Every case becomes an `EvalCaseRecord` with an
`AnswerKind` (`Answered`, `Abstained`, `Empty`, `Failed`) and a `CaseOutcome`
from `CaseOutcomeClassifier`:

- an empty or failed answer is `Fail`; an abstention is `Pass` on an
  unanswerable case and `Fail` otherwise; an answer to an unanswerable case is `Fail`;
- a judge that throws, or returns a verdict that is not one of its three labels,
  makes the case `JudgeError` (it is never half credit);
- an answer the judge found no claim in is `Unscored`;
- a number that contradicts the reference is `Fail`; otherwise the case passes
  at faithfulness 0.8 or more (`OutcomePolicy`).

The pass rate is pass / (pass + fail); unscored cases and judge errors are
reported beside it, never folded in. Each record also keeps the
`EvidenceIdentity` (document, version, chunk text hash, locator, chunk id) of
every source placed in the prompt.

`--record <file.jsonl>` writes the run while it happens: line 1 is
`{ "schemaVersion": 4, "identity": { ... } }`, then one case per line, each
flushed. `JsonlEvalRunReader` refuses a torn line. CI uploads the file as the
`eval-run` artifact.

## Gate rules

The baseline (`eval-baseline.json`, schema version 4) is the JSON form of an
`EvalRunRecord`, keyed by case id. Its identity records the gold set name and
file hash, the corpus fingerprint, K, the generator and the judge. A schema 3
baseline is refused: re-record it. The gate (`PairedComparer` plus
`PairedGate`) **fails closed** (exit 2) when the baseline is missing (unless
`--bootstrap-baseline` is passed), malformed, recorded under another identity,
or lists a case twice; when a case is in only one of the two runs (a dropped
case cannot silently improve a rate); and when this run or the baseline has any
judge error (a case the baseline could not grade has no reference outcome).
`--write-baseline` and `--bootstrap-baseline` refuse (exit 2, nothing written)
a run with any judge error, so such a baseline is never recorded in the first
place. It **blocks** (exit 1) when:

- the paired bootstrap CI of the per-case faithfulness delta, or of the
  per-case reference-correctness delta, lies below zero (over the cases scored
  in both runs);
- McNemar's test on retrieval-hit flips, on answered/unanswered flips, or on
  pass/fail flips, is significant with more regressions than fixes;
- a drop exceeds its tolerance: `--max-hit-rate-drop` (default 0.02),
  `--max-faithfulness-drop` (0.03), `--max-correctness-drop` (0.03),
  `--max-answer-rate-drop` (0).

`--recall-threshold` and `--faithfulness-threshold` are deprecated aliases of
the first two (the old name compared hit-rate, not recall).

**Why absolute tolerances at all, and why these.** Chapter 23 argues against
gating on absolute thresholds, and the significance tests above are the main
gate. The absolute drops are a backstop for a set this small, where a paired
test has little power. Read them against the set size: with 36 answerable
cases, one hit or one answered case is 0.028, so `--max-hit-rate-drop 0.02`
tolerates no lost hit and `--max-answer-rate-drop 0` no lost answer. One case
falling from a typical faithfulness or correctness of about 0.8 to 0 moves the
mean by about 0.02 (faithfulness over 36 cases, correctness over all 40). So
the 0.03 tolerances let one such case through to the paired bootstrap and
block two. That is deliberately tight for correctness: a case goes to 0 when
the answer contradicts a reference number, and wrong numbers in HR answers are
the regression this check exists for. On the 12-case set of the first edition
the same 0.03 blocked any single case; the tolerance did not change, the set
did. The tolerances are not a quality bar; revisit them whenever the set size
changes, and record why.

The offline generator is a deterministic extractive fake (it answers with the
source sentence sharing the most content words with the question, and abstains
when that sentence shares only one word with a question of three or more) and
the offline judge measures word overlap, so a wrong number in an answer can
still score as faithful. The reference-correctness check is what catches it:
in the committed run, `manager-resignation-notice` is answered with the
employee sentence ("two weeks"), faithfulness 1.0, correctness 0 because the
reference says four weeks; and the test
`Answers_that_state_the_wrong_number_block_the_gate` proves the gate blocks a
generator that swaps numbers. The offline pair makes CI reproducible with no
key; it is not a quality benchmark. Use `--generator configured --judge
configured` for a model run.

## Release floor: regression is not quality

The gate above compares a run with its baseline. It passes a run that is exactly
as good as the baseline, and says nothing about whether the baseline was any
good: the committed offline run passes it with 6 of its 40 cases failing. The
release floor asks the other question, with fixed numbers:

- `--min-pass-rate <x>` blocks (exit 1) when pass / (pass + fail) is below `x`;
- `--min-correctness <x>` blocks (exit 1) when mean reference correctness over
  every case is below `x`.

The floor is checked with or without a baseline and prints its own lines
(`RELEASE FLOOR: PASS`, `RELEASE FLOOR: BLOCK — ...`), apart from the `GATE:`
lines, so a log shows which question failed. When both run, the stricter exit
code wins: a regression or a run below the floor exits 1, a refusal of either
exits 2. The floor refuses a run with a judge error (exit 2): a pass rate over
only the cases that happened to grade could clear it.

The floor belongs on a real-model run. On the offline pair it only measures the
fake. The values above come from the dated Ollama runs in
`docs/qualification/real-model-eval.md`, which records the models, digests,
numbers and why those floors were chosen.

**A judge that is not the generator.** `--judge-config <file.json>` gives the
judge its own `SmartDocs:Llm` section (it needs `--judge configured`); without
it the judge uses `--config`, and the model grades its own answers.
`SmartDocs__Llm__*` environment variables apply to both, so set the models in the
files. The `ollama/*.Modelfile` pair pins an 8K context window on `llama3.2`
(generator) and `llama3.1:8b` (judge) so both stay loaded together on a CPU-only
machine; `eval.ollama.json` and `eval.ollama-judge.json` point at them.
