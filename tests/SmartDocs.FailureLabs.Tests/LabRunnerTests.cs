namespace SmartDocs.FailureLabs.Tests;

public sealed class LabRunnerTests
{
    [Fact]
    public async Task List_prints_every_lab_and_exits_zero()
    {
        var (exit, output, _) = await RunAsync("list");

        Assert.Equal(LabRunner.InvariantHeld, exit);
        Assert.All(FailureLabCatalog.All, l => Assert.Contains(l.Name, output, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_broken_run_prints_the_evidence_and_exits_one()
    {
        var (exit, output, _) = await RunAsync("cross-tenant-cache", "--variant", "broken");

        Assert.Equal(LabRunner.InvariantBroken, exit);
        Assert.Contains("== cross-tenant-cache (broken) ==", output, StringComparison.Ordinal);
        Assert.Contains("fabrikam.answerTenant: contoso", output, StringComparison.Ordinal);
        Assert.Contains("result: BROKEN", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fixed_run_of_every_lab_exits_zero()
    {
        var (exit, output, _) = await RunAsync("all", "--variant", "fixed");

        Assert.Equal(LabRunner.InvariantHeld, exit);
        Assert.Equal(FailureLabCatalog.All.Count, CountOf(output, "result: HOLDS"));
    }

    [Theory]
    [InlineData]
    [InlineData("no-such-lab")]
    [InlineData("stale-generation", "--variant")]
    [InlineData("stale-generation", "--variant", "sideways")]
    [InlineData("stale-generation", "--variant", "1")]
    [InlineData("stale-generation", "cross-tenant-cache")]
    public async Task A_usage_error_exits_two(params string[] args)
    {
        var (exit, _, error) = await RunAsync(args);

        Assert.Equal(LabRunner.UsageError, exit);
        Assert.Contains("usage: FailureLabs", error, StringComparison.Ordinal);
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await LabRunner.RunAsync(args, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }
}
