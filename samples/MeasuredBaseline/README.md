# MeasuredBaseline — a first recorded baseline (Chapter 3)

Runs the HR gold set (`data/eval-sets/smartdocs-hr.jsonl`, 40 cases) through
retrieval → prompt → generation and records every case, then compares runs case by
case.

```bash
dotnet run --project samples/MeasuredBaseline                       # prints the report
dotnet run --project samples/MeasuredBaseline -- --out baseline-out  # also keeps the three JSONL run records
```

## What runs

| Step | Type | Offline stand-in |
|---|---|---|
| Embeddings | `HashingEmbeddingGenerator` (Core) | bag of words, 256 dimensions |
| Retrieval | `DenseRetriever` over `InMemoryVectorStore` | — |
| Generation | `RagPipeline` + `OfflineExtractiveChatClient` (Core) | quotes the retrieved sources |
| Judge | `GenerationEvaluator` + `WordOverlapJudge` | **a word-overlap stand-in for an LLM judge** |
| Correctness | `ReferenceCorrectness` | token F1 plus a number check against the reference answer |
| Outcome | `CaseOutcomeClassifier` | Pass, Fail, Unscored or JudgeError |
| Record | `JsonlEvalResultRecorder` | one schema 4 JSONL file per run |

The clients are the Core offline clients, called directly: no host, no composition,
no key. The sample refuses to run when the gold set no longer matches its manifest
(case count, file hash, corpus fingerprint). `HrCorpus` is the eval runner's corpus,
and a unit test fails if the two copies drift.

## The experiment

The gold set is recorded at K=3 and at K=5, then K=5 is run a second time.
`PairedComparer` pairs the runs by case id, and `PairedGate` gives the verdict a
release gate would give:

- **K=3 against K=5** is paired case by case (outcome flips, hit flips, the four
  drops), but the gate **refuses** it (exit 2): K is part of the run identity, so a
  K change is an experiment you read, not a regression the gate can rule on.
- **K=5 against its re-run** has no flips and **passes** (exit 0): the offline
  pipeline is deterministic.

Observed output (offline; only the run ids change between runs):

| Run | Pass | Fail | Unscored | Judge error | Hit rate | Answer rate | Pass rate |
|---|---:|---:|---:|---:|---:|---:|---:|
| K=3 | 33 | 7 | 0 | 0 | 0.917 | 0.833 | 0.825 |
| K=5 | 34 | 6 | 0 | 0 | 0.944 | 0.861 | 0.850 |
| K=5 re-run | 34 | 6 | 0 | 0 | 0.944 | 0.861 | 0.850 |

K=3 → K=5 fixes one case and breaks none (McNemar p = 1.000: one flip proves
nothing). Hit rate and answer rate are over the 36 answerable cases; pass rate is
Pass / (Pass + Fail).
