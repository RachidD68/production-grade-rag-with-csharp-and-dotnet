# Chapter 3 reference: run records and retrieval units

Chapter 3 (*Your First Measured RAG Baseline*) builds a measured baseline with
`samples/MeasuredBaseline`. The chapter keeps the decisions (what a run must
record, which unit a retrieval metric counts); this page keeps the type-level
detail it used to print.

## The manifest check

Before a single case runs, `BaselineData.Load` checks the gold set against
`data/eval-sets/smartdocs-hr.manifest.json`: the case count, the SHA-256 of the
file (CRLF normalized to LF first) and the corpus fingerprint. Each case must
also name documents that exist in the corpus, and ids must be unique. Every
problem is collected before the run refuses:

```csharp
// from samples/MeasuredBaseline/BaselineData.cs
var hash = HashFile(paths.GoldSetPath);
var fingerprint = HrCorpus.Fingerprint(corpus);
var problems = new List<string>();
if (manifest.CaseCount != cases.Count)
{
    problems.Add($"the manifest says {manifest.CaseCount} cases, the file holds {cases.Count}");
}
// ... the same check for jsonlSha256 and corpusFingerprint
if (problems.Count > 0)
{
    throw new BaselineDataException($"the gold set does not match its manifest: {string.Join("; ", problems)}.");
}
```

The sample prints `Refused: ...` and exits with code 2.

## The recorder contract

A run reports each case to an `IEvalResultRecorder` as soon as it is scored:

```csharp
// from src/SmartDocs.Evaluation/Runs/EvalResultRecorders.cs
public interface IEvalResultRecorder : IAsyncDisposable
{
    /// <summary>Start the run. Called once, before any case.</summary>
    ValueTask BeginAsync(EvalRunIdentity identity, CancellationToken cancellationToken = default);

    /// <summary>Record one finished case.</summary>
    ValueTask RecordAsync(EvalCaseRecord record, CancellationToken cancellationToken = default);

    /// <summary>Finish the run and return it. No case can be recorded afterwards.</summary>
    ValueTask<EvalRunRecord> CompleteAsync(CancellationToken cancellationToken = default);
}
```

Two implementations ship in `SmartDocs.Evaluation.Runs`:

- `InMemoryEvalResultRecorder` keeps the run in memory, for tests.
- `JsonlEvalResultRecorder` writes JSON Lines as the run happens: line 1 holds
  the schema version and the `EvalRunIdentity`, then one case per line, each
  flushed as soon as it is recorded. A run that crashes at case 31 leaves thirty
  readable cases on disk, and `JsonlEvalRunReader` refuses a torn last line.

## What one case line holds

Each case line is an `EvalCaseRecord` (`src/SmartDocs.Evaluation/Runs/EvalRunModel.cs`).
In the schema-4 files the sample writes, a line carries the following; fields
with nothing to say (`error`, `judgeError`) are left out of the line:

| Field | Meaning |
|---|---|
| `caseId`, `query` | The gold case's stable id and its question |
| `expectAbstain` | True when the case names no relevant document |
| `outcome` | `Pass`, `Fail`, `Unscored` or `JudgeError` (`CaseOutcomeClassifier`) |
| `answer` | The answer kind: `Answered`, `Abstained`, `Empty` or `Failed` |
| `hit` | A chunk of a gold document was in the top K |
| `faithfulness`, `supportedClaims`, `partiallySupportedClaims`, `notSupportedClaims` | The judge's verdict, claim by claim |
| `correctness`, `referenceF1` | Agreement with the reference answer |
| `numbersConsistent`, `contradictions` | The number check of `ReferenceCorrectness` |
| `citesGold` | The answer cites a gold document with a `[Source N]` marker |
| `referenceSupport` | The harness check that grades the reference answer against the retrieved passages (kept from the first edition, labeled as a harness check) |
| `sourceChunkIds`, `evidence` | The prompt's chunk ids in rank order, with each one's evidence identity (document id, content hash, character span) |
| `answerText` | The generated answer |
| `judgeError` | Why the judge failed, when the outcome is `JudgeError` |
| `error` | The exception type and message when the pipeline threw (answer kind `Failed`) |
| `latency` | Wall time for the case |

That is the minimum to answer "what happened on this case?" months later
without rerunning anything.

## The first-edition nDCG defect

The first edition's evaluator summed the gain for every relevant *chunk* but
built the ideal from the number of relevant *documents*:

- Relevant {A}, hits A#0, A#1 at K = 2: DCG = 1 + 1/log2(3) ≈ 1.631 over an
  ideal of 1, so it reported an nDCG of **1.631**.
- Relevant {A, B}, A returned three times: it scored **1.3066**, while the
  perfect ranking A, B, X scored 1.0.

Nobody noticed, because every shipped corpus had one chunk per document. The
fixed `RetrievalEvaluator` credits each relevant key once, at its first slot.
`tests/SmartDocs.UnitTests/Evaluation/RetrievalEvaluatorTests.cs` pins both
counterexamples: A#0, A#1 against {A} at K = 2 now scores nDCG 1.0 with
precision 0.5, and A three times against {A, B} scores 0.6131.

## The credit-once loop

*Moved out of the book on 2026-11-25.* The fixed evaluator walks the top-K
slots once and credits each relevant key at its first slot; the ideal is built
from the same keys:

```csharp
// from src/SmartDocs.Evaluation/RetrievalEvaluator.cs
// Walk the top-K slots once; credit each relevant key at its first slot.
var credited = new HashSet<string>(StringComparer.Ordinal);
double dcg = 0;
int firstRelevantRank = 0;
int slots = Math.Min(k, hits.Count);
for (int i = 0; i < slots; i++)
{
    var key = relevanceKey(hits[i]);
    if (!relevant.Contains(key) || !credited.Add(key))
    {
        continue;
    }
    dcg += 1.0 / Math.Log2(i + 2);
    if (firstRelevantRank == 0)
    {
        firstRelevantRank = i + 1;
    }
}

double idcg = 0;
for (int i = 0; i < Math.Min(k, relevant.Count); i++)
{
    idcg += 1.0 / Math.Log2(i + 2);
}
```

## The run header line

*Moved out of the book on 2026-11-25.* Line 1 of a `JsonlEvalResultRecorder`
file holds the schema version and the `EvalRunIdentity`. The header of the
sample's K=5 run (2026-11-22), spread out for print:

```json
{"schemaVersion":4,
 "identity":{
   "runId":"baseline-k5-20261122T184923Z-9eac2acb",
   "goldSetName":"smartdocs-hr",
   "goldSetSha256":"sha256:83558e25432a86c278546c490edbabda92a23847363a7c4b7e5c5cda91b64a5b",
   "corpusFingerprint":"sha256:331dac692bfa3056f35229c734de5e9328826cb97c7bb35d228be99402447d03",
   "k":5,
   "generator":"offline-extractive",
   "judge":"sample-word-overlap", ...}}
```

## Passage-level evaluation

For passage-level evaluation, pass a relevance key of
`hit => hit.Chunk.ChunkId` with chunk ids in the gold labels, or use
`PassageMetrics` (`src/SmartDocs.Evaluation/Runs/PassageMetrics.cs`), which
matches a chunk only when its document id and section path match a
`PassageQrel`. Labels, key and ideal ranking must name the same unit. Graded
relevance needs graded labels; the book's evaluation chapter covers collecting
and auditing them, and Appendix I works through the nDCG arithmetic.
