// Measured baseline (Chapter 3).
//
// Records the HR gold set (data/eval-sets/smartdocs-hr.jsonl, 40 cases, pinned by
// its manifest) through retrieval -> prompt -> generation, with the Core offline
// clients called directly:
//
//   HashingEmbeddingGenerator    bag-of-words embeddings for dense retrieval
//   OfflineExtractiveChatClient  answers by quoting the retrieved sources
//   WordOverlapJudge             a labelled stand-in for an LLM faithfulness judge
//
// Each case becomes an EvalCaseRecord with one of four outcomes (Pass, Fail,
// Unscored, JudgeError), written by JsonlEvalResultRecorder as soon as it is scored.
// The run is recorded at K=3 and K=5, then K=5 is run again. PairedComparer pairs
// the runs case by case, and PairedGate gives the verdict a release gate would give.
//
// Run:
//   dotnet run --project samples/MeasuredBaseline
//   dotnet run --project samples/MeasuredBaseline -- --out baseline-out

using RagInDotNet.Samples.MeasuredBaseline;

const string Usage = "usage: MeasuredBaseline [--out <dir>]";

string? outDir = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--out" && i + 1 < args.Length)
    {
        outDir = args[++i];
    }
    else
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}

BaselineData data;
try
{
    data = BaselineData.Load(BaselinePaths.NextToApp());
}
catch (BaselineDataException ex)
{
    Console.Error.WriteLine($"Refused: {ex.Message}");
    return 2;
}

var keep = outDir is not null;
outDir ??= Path.Combine(Path.GetTempPath(), "measured-baseline-" + Guid.NewGuid().ToString("N")[..8]);
var report = await BaselineExperiment.RunAsync(data, outDir).ConfigureAwait(false);
Console.WriteLine(BaselineExperiment.ToMarkdown(report));
if (keep)
{
    Console.WriteLine($"Run records written to {Path.GetFullPath(outDir)}.");
}
else
{
    Directory.Delete(outDir, recursive: true);
}
return 0;
