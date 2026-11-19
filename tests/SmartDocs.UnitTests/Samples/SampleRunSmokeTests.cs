using System.Diagnostics;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// Two offline samples whose whole demo lives in top-level statements:
/// HumanInTheLoopApproval (Chapter 26) and TrustByDesign (Chapter 27). The test
/// project references both, so their builds sit next to the test assembly; each
/// test runs one of them as a child process and checks the exit code and the lines
/// the chapter prints.
/// </summary>
public sealed class SampleRunSmokeTests
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task HumanInTheLoopApproval_runs_every_approval_outcome_offline()
    {
        var run = await RunAsync("HumanInTheLoopApproval");

        Assert.True(run.ExitCode == 0, $"Expected exit 0, got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.StartsWith("=== Human-in-the-loop tool approval", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requested for tag_document -> APPROVED by a person", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requested for delete_document -> DENIED by a person", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requests: 1 (left unanswered)", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"delete_document\s+0", run.Output);
        Assert.Contains("All approval outcomes as expected.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrustByDesign_erases_across_generations_and_signs_the_receipt_offline()
    {
        var run = await RunAsync("TrustByDesign");

        Assert.True(run.ExitCode == 0, $"Expected exit 0, got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.StartsWith("=== Trust by Design ===", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"index-generations\s+erased 3\s+remaining 0\s+verified True", run.Output);
        Assert.Matches(@"agent-sessions\s+erased 2\s+remaining 0\s+verified True", run.Output);
        Assert.Contains("--- Rollback ---", run.Output, StringComparison.Ordinal);
        Assert.Contains("--- Signed erasure receipt ---", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("verified False", run.Output, StringComparison.Ordinal);
        Assert.EndsWith("Done.", run.Output.TrimEnd(), StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string sample)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, sample + ".dll");
        Assert.True(File.Exists(dll), $"{sample}.dll is not next to the test assembly; the project reference is missing.");

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(dll);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        using var timeout = new CancellationTokenSource(RunTimeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{sample} did not finish within {RunTimeout}.");
        }
        return (process.ExitCode, await output, await error);
    }
}
