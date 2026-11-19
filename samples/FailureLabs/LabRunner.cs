namespace SmartDocs.FailureLabs;

/// <summary>
/// The console runner behind <c>Program.cs</c>. Exit codes: 0 when every lab that ran
/// kept its invariant, 1 when at least one broke it, 2 on a usage error. Reference only.
/// </summary>
internal static class LabRunner
{
    public const int InvariantHeld = 0;
    public const int InvariantBroken = 1;
    public const int UsageError = 2;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!TryParse(args, out var selection, out var variant, out var problem))
        {
            await error.WriteLineAsync(problem).ConfigureAwait(false);
            await error.WriteLineAsync(Usage()).ConfigureAwait(false);
            return UsageError;
        }

        if (string.Equals(selection, "list", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var lab in FailureLabCatalog.All)
            {
                await output.WriteLineAsync($"{lab.Name,-22} {lab.Invariant}").ConfigureAwait(false);
            }
            return InvariantHeld;
        }

        IReadOnlyList<IFailureLab> labs;
        if (string.Equals(selection, "all", StringComparison.OrdinalIgnoreCase))
        {
            labs = FailureLabCatalog.All;
        }
        else if (FailureLabCatalog.Find(selection) is { } one)
        {
            labs = [one];
        }
        else
        {
            await error.WriteLineAsync($"unknown lab '{selection}'").ConfigureAwait(false);
            await error.WriteLineAsync(Usage()).ConfigureAwait(false);
            return UsageError;
        }

        var exit = InvariantHeld;
        foreach (var lab in labs)
        {
            var state = variant ?? LabVariantSelector.FromEnvironment(lab.Name);
            var observation = await lab.RunAsync(state, ct).ConfigureAwait(false);
            await WriteAsync(output, observation).ConfigureAwait(false);
            if (!observation.InvariantHolds)
            {
                exit = InvariantBroken;
            }
        }
        return exit;
    }

    public static string Usage() =>
        "usage: FailureLabs <lab>|all|list [--variant broken|fixed]\n"
        + "  labs: " + string.Join(", ", FailureLabCatalog.All.Select(l => l.Name)) + "\n"
        + "  without --variant, each lab reads " + LabVariantSelector.VariablePrefix + "<NAME> (broken | anything else = fixed)";

    private static bool TryParse(string[] args, out string selection, out LabVariant? variant, out string problem)
    {
        selection = string.Empty;
        variant = null;
        problem = string.Empty;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--variant", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !Enum.TryParse<LabVariant>(args[i + 1], ignoreCase: true, out var parsed)
                    || !Enum.IsDefined(parsed) || int.TryParse(args[i + 1], out _))
                {
                    problem = "--variant takes 'broken' or 'fixed'";
                    return false;
                }
                variant = parsed;
                i++;
            }
            else if (selection.Length == 0 && !arg.StartsWith('-'))
            {
                selection = arg;
            }
            else
            {
                problem = $"unexpected argument '{arg}'";
                return false;
            }
        }
        if (selection.Length == 0)
        {
            problem = "name a lab, 'all' or 'list'";
            return false;
        }
        return true;
    }

    private static async Task WriteAsync(TextWriter output, LabObservation observation)
    {
        await output.WriteLineAsync($"== {observation.Lab} ({observation.Variant.ToString().ToLowerInvariant()}) ==").ConfigureAwait(false);
        await output.WriteLineAsync($"invariant: {observation.Invariant}").ConfigureAwait(false);
        foreach (var (name, value) in observation.Evidence)
        {
            await output.WriteLineAsync($"  {name}: {value}").ConfigureAwait(false);
        }
        await output.WriteLineAsync($"result: {(observation.InvariantHolds ? "HOLDS" : "BROKEN")}").ConfigureAwait(false);
        await output.WriteLineAsync().ConfigureAwait(false);
    }
}
