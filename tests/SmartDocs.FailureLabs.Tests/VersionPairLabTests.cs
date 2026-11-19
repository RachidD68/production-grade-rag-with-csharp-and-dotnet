using System.Diagnostics;
using SmartDocs.TestSupport;

namespace SmartDocs.FailureLabs.Tests;

/// <summary>
/// The version-pair lab (samples/FailureLabs.VersionPair) is outside the solution, so
/// this test builds and runs it with <c>dotnet run</c>, once per pin set. Each run is a
/// restore and a build, which is why the test is gated: CI sets RUN_BUILD_LABS=1 in its
/// own step.
/// </summary>
public sealed class VersionPairLabTests
{
    private const string Gate = "RUN_BUILD_LABS";
    private const string HowToRun = "run: dotnet test tests/SmartDocs.FailureLabs.Tests --filter VersionPairLabTests";
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);

    [RequiresEnvFact(Gate, HowToRun)]
    public async Task Broken_pin_set_builds_but_fails_to_load_a_type()
    {
        var run = await RunLabAsync("Broken");

        Assert.True(run.ExitCode == 3, $"Expected exit 3 (load failure), got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.Contains("System.TypeLoadException", run.Error, StringComparison.Ordinal);
        Assert.Contains("OpenAI.Responses.GlobalMcpToolCallApprovalPolicy", run.Error, StringComparison.Ordinal);
    }

    [RequiresEnvFact(Gate, HowToRun)]
    public async Task Fixed_pin_set_builds_and_loads_every_type()
    {
        var run = await RunLabAsync("Fixed");

        Assert.True(run.ExitCode == 0, $"Expected exit 0 (types loaded), got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.Contains("types loaded", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("TypeLoadException", run.Error, StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunLabAsync(string variant)
    {
        var project = Path.Combine(RepositoryRoot(), "samples", "FailureLabs.VersionPair", "VersionPairLab.csproj");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "run", "--project", project, $"--property:LabVariant={variant}" })
        {
            start.ArgumentList.Add(arg);
        }
        // The test host's MSBuild variables must not leak into the child build.
        foreach (var name in new[] { "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildLoadMicrosoftTargetsReadOnly" })
        {
            start.Environment.Remove(name);
        }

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
            throw new TimeoutException($"dotnet run of the {variant} pin set did not finish within {RunTimeout}.");
        }
        return (process.ExitCode, await output, await error);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException($"RAG-in-DotNet.slnx not found above '{AppContext.BaseDirectory}'.");
    }
}
