# Qualification record — real-model eval and the release floor (2026-11-22)

The offline eval gate (`tools/eval-runner --gate`) passes because the run matches
its committed baseline, not because the answers are good: its generator is a
deterministic extractive fake and its judge counts overlapping words. This file
records the first real-model runs of the same 40-case gold set, with a judge that
is a different model from the generator, and the absolute release floor chosen
from them.

The two questions are separate and the runner now asks both:

- **Regression gate** (`--gate` / `--baseline`): did this run get worse than the
  baseline? Paired tests and drop tolerances, case by case.
- **Release floor** (`--min-pass-rate`, `--min-correctness`): is this run good
  enough to ship? Fixed minimums, checked with or without a baseline.

A run passes only when both pass. The stricter exit code wins: 1 when either
blocks, 2 when either refuses (a missing or mismatched baseline, a judge error).

This is a dated measurement on one machine with small local models. It is not a
benchmark of those models, and its numbers do not transfer to another model pair.

## Environment

- Windows 11 Pro; Intel Core i7-4790 (4 cores, 8 threads), 24 GB RAM, no GPU:
  every model ran 100% on CPU.
- .NET SDK 11.0.100 building `net10.0` with `LangVersion` 14 (`global.json`
  `rollForward: latestMajor`); runtime 10.0.15.
- Ollama 0.40.17 at `http://localhost:11434`.
- Companion repo branch `edition-2`, eval set `smartdocs-hr` (40 cases: 36
  answerable, 4 unanswerable), gold-set hash
  `sha256:83558e25432a86c278546c490edbabda92a23847363a7c4b7e5c5cda91b64a5b`,
  corpus fingerprint
  `sha256:331dac692bfa3056f35229c734de5e9328826cb97c7bb35d228be99402447d03`, K = 5.
- Retrieval is the eval runner's offline hashing-embedding retriever in every
  run, so retrieval numbers are identical across runs (hit-rate@5 94.4%,
  recall@5 94.4%, MRR 0.854). The real-model runs measure generation and
  judging over that fixed retriever, not a production retrieval stack.

## Models

| Role | Ollama tag | Built from | Base digest | Size | Quantization |
|---|---|---|---|---|---|
| Generator | `smartdocs-eval-gen` (`eb4acf1b6557…`) | `llama3.2` | `a80c4f17acd55265feec403c7aef86be0c25983ab279d83f3bcd3abbcb5b8b72` | 3.2B | Q4_K_M |
| Judge | `smartdocs-eval-judge` (`9ac7e38d2827…`) | `llama3.1:8b` | `46e0c10c039e019119339687c3c1757cc81b9da49709a3b3924863ba87ca666e` | 8.0B | Q4_K_M |

The two tags are the base models with `num_ctx 8192`
(`tools/eval-runner/ollama/generator.Modelfile`, `judge.Modelfile`). This
Ollama install defaults to a 65,536-token window, which made each model 10 to
14 GB resident; at 8K the generator takes 3.1 GB and the judge 6.3 GB, so both
stay loaded side by side instead of being swapped on every case. The longest
eval prompt is five short HR chunks, well inside 8K.

**phi4 was not run.** `phi4:latest` (14.7B, digest `ac896e5b8b34…`) was the
intended generator. Three load attempts on this machine ended with Ollama's
`timed out waiting for llama-server to start`: the disk read the 9.1 GB weights
at about 14 MB/s (9,053,114,464 bytes in 630 s), which puts a cold load past
Ollama's start timeout. The generator here is therefore the 3.2B `llama3.2`.

## Commands

```bash
# Once: the two 8K-context tags
ollama create smartdocs-eval-gen   -f tools/eval-runner/ollama/generator.Modelfile
ollama create smartdocs-eval-judge -f tools/eval-runner/ollama/judge.Modelfile

# Run 1: measure, record, and save the run as the real-model baseline
dotnet run --project tools/eval-runner -c Release -- \
  --generator configured --config tools/eval-runner/eval.ollama.json \
  --judge configured --judge-config tools/eval-runner/eval.ollama-judge.json \
  --record tools/eval-runner/qualification/2026-11-22-run1.jsonl \
  --write-baseline tools/eval-runner/qualification/2026-11-22-baseline.ollama.json

# Runs 2 and 3: regression gate against run 1 plus the release floor
dotnet run --project tools/eval-runner -c Release -- \
  --generator configured --config tools/eval-runner/eval.ollama.json \
  --judge configured --judge-config tools/eval-runner/eval.ollama-judge.json \
  --baseline tools/eval-runner/qualification/2026-11-22-baseline.ollama.json \
  --min-pass-rate 0.75 --min-correctness 0.70

# The offline gate CI runs, unchanged
dotnet run --project tools/eval-runner -c Release -- --gate --generator offline
```

Run 1 also passed `--report <file>` and wrote its baseline to a scratch path
that was then copied to the file above; runs 2 and 3 passed `--record` with
their own `.jsonl` paths. Run 2 used a provisional floor of `--min-pass-rate 0.70 --min-correctness 0.65`;
run 3 used the floor chosen below. The baseline file is run 1's record
(`2026-11-22-baseline.ollama.json`); the three run records are the
`2026-11-22-run*.jsonl` files beside it.

## Results

| | Offline (fake pair) | Run 1 | Run 2 | Run 3 |
|---|---|---|---|---|
| Run id | `…182741Z-24460792` | `…181001Z-f7880180` | `…181916Z-52eaf635` | `…182811Z-7c2cdeaf` |
| Outcomes (pass / fail / unscored / judge errors) | 34 / 6 / 0 / 0 | 33 / 7 / 0 / 0 | 35 / 5 / 0 / 0 | 34 / 6 / 0 / 0 |
| Pass rate (Wilson 95% CI) | 85.0% [70.9, 92.9] | 82.5% [68.0, 91.3] | 87.5% [73.9, 94.5] | 85.0% [70.9, 92.9] |
| Correctness, mean over 40 (bootstrap CI) | 0.688 [0.550, 0.815] | 0.754 [0.666, 0.831] | 0.732 [0.637, 0.819] | 0.738 [0.645, 0.819] |
| Faithfulness, mean over 36 (bootstrap CI) | 0.861 [0.722, 0.972] | 0.868 [0.764, 0.951] | 0.896 [0.792, 0.972] | 0.882 [0.778, 0.965] |
| Faithfulness, answered only | 1.000 (31) | 0.947 (33) | 0.977 (33) | 0.962 (33) |
| Answer rate (answerable) | 86.1% | 91.7% | 91.7% | 91.7% |
| Abstention on the 4 unanswerable | 4 of 4 | 4 of 4 | 4 of 4 | 4 of 4 |
| Cites a gold document | 80.6% | 80.6% | 66.7% | 80.6% |
| Number contradictions | 1 | 0 | 0 | 0 |
| Regression gate | PASS (vs `eval-baseline.json`) | — (wrote the baseline) | PASS (vs run 1) | PASS (vs run 1) |
| Release floor | — | — | PASS (0.70 / 0.65) | PASS (0.75 / 0.70) |
| Exit code | 0 | 0 | 0 | 0 |
| Wall time | 1 min 11.2 s (includes the build) | 8 min 46.7 s | 6 min 30.7 s | 6 min 35.0 s |

Run 2 against run 1: pass flips 1 regression and 3 fixes (McNemar p = 0.617),
faithfulness delta +0.028 (95% CI [-0.007, 0.069]), correctness delta -0.022
([-0.058, 0.010]). Run 3 against run 1: 1 regression and 2 fixes (p = 1.000),
faithfulness +0.014 ([-0.028, 0.056]), correctness -0.016 ([-0.046, 0.011]).
Both are within noise, so the gate passed both.

The offline gate with the chosen floor added
(`--gate --generator offline --min-pass-rate 0.75 --min-correctness 0.70`)
prints `GATE: PASS — no gate rule blocked.` and then
`RELEASE FLOOR: BLOCK — correctness 0.688 is below the floor 0.700 (mean over every case).`,
exit 1: a run that matches its baseline exactly, below the floor. The floor is
not meant for the offline pair and CI does not pass it there; this only shows
the two verdicts are independent.

### Where the real model failed (run 1)

- **Retrieval misses, correct abstention, still a fail** (`remote-core-hours`,
  `certification-exam-budget`): the gold document was not in the top 5, the
  model said it did not know. The answer is honest and the case fails.
- **Abstained with the answer in context** (`home-office-stipend`).
- **Answered a different question** (`sick-leave-limit`): asked about a cap, it
  quoted the medical-certificate rule; the judge marked one of two sentences
  not supported, correctness 0.21.
- **Partially supported claims** (`vacation-rollover`, `parental-leave-notice`,
  `jury-duty-pay`): the judge graded a sentence PARTIALLY_SUPPORTED, which keeps
  faithfulness under the 0.8 pass bar. In runs 2 and 3 some of these flipped to
  pass; most run-to-run movement is here.

"Cites a gold document" counts only bracketed `[Source N]` markers. The model
sometimes writes "According to Source 1" without brackets, which the check does
not count; that, not retrieval, moves this number between runs.

## The release floor: `--min-pass-rate 0.75 --min-correctness 0.70`

Across the three real-model runs the pass rate spanned 82.5% to 87.5% (33 to 35
of 40 cases) and correctness 0.732 to 0.754. The largest run-to-run swing was 2
cases and 0.022.

- **Pass rate 0.75** is 30 of 40 cases: three fewer passes than the worst run.
  Sampling noise of the size observed does not reach it. Three more failures
  than the worst run land exactly on the floor and still pass; a fourth blocks.
- **Correctness 0.70** sits 0.032 below the worst run. One case falling from a
  typical 0.8 to 0 (a contradicted number scores 0) moves the mean by 0.02, so
  one such case passes and two block. That is tight on purpose: wrong numbers in
  HR answers are the failure this metric exists for.

Both floors sit inside the runs' 95% confidence intervals (pass-rate lower
bound 68.0%, correctness lower bound 0.637 in the worst run), so they do not
claim the model is "at least 75% correct" in general. They claim that this
model pair, on this set, has not dropped below the worst result we measured by
more than the noise we saw. Re-measure and re-choose them when the generator,
the judge, the prompt template or the gold set changes, and record the new runs
here.

## Caveats

- **Small, local models.** A 3.2B generator and an 8B judge, 4-bit quantized,
  on CPU. A production model would score differently; these numbers are not a
  stand-in for it.
- **Judge bias.** The judge is a different model from the generator, but the
  same family (Llama). Shared training data can make a judge lenient toward its
  family's phrasing. A judge from another family (`gemma4` is installed) was
  not run in this session; it is the obvious next measurement.
- **Unpinned sampling.** The harness does not set temperature, so both models
  sample at their Ollama defaults. Runs 1 to 3 differ for that reason alone; the
  variance above is that noise, measured three times.
- **Forty cases is small.** A pass-rate interval is about ±11 points wide at
  n = 40. One case is 2.5 points of pass rate.
- **What correctness is.** Token F1 against a hand-written reference answer,
  with 0 for a contradicted number. It rewards wording close to the reference
  and is a heuristic, not a semantic equivalence check.
- **Fixed toy retriever.** Retrieval is the runner's offline hashing retriever
  over 19 single-chunk documents; two of the seven run-1 failures are retrieval
  misses that a better retriever would change.
