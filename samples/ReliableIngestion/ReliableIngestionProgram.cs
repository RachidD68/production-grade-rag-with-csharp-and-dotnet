namespace RagInDotNet.Samples.ReliableIngestion;

/// <summary>The command line of the sample: parse the arguments, run the demo, print it.</summary>
internal static class ReliableIngestionProgram
{
    public const string Usage = "usage: ReliableIngestion [--dir <empty folder>]";

    /// <summary>
    /// Run the sample. Without <c>--dir</c> the state goes to a new folder under
    /// <paramref name="tempRoot"/>, which is deleted afterwards.
    /// </summary>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args, TextWriter output, TextWriter error, string tempRoot, Action<string>? checkpoint = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        string? dir = null;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Count)
            {
                dir = args[++i];
            }
            else
            {
                error.WriteLine(Usage);
                return 2;
            }
        }

        var keep = dir is not null;
        dir ??= Path.Combine(tempRoot, "reliable-ingestion-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            IngestionReport report;
            try
            {
                report = await ReliableIngestionDemo.RunAsync(dir, checkpoint).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (keep)
            {
                error.WriteLine($"Refused: {ex.Message}");
                return 2;
            }

            foreach (var line in report.Lines)
            {
                output.WriteLine(line);
            }
            if (keep)
            {
                output.WriteLine($"State kept in {Path.GetFullPath(dir)}.");
            }
            return 0;
        }
        finally
        {
            // A temporary folder goes even when the run fails; a --dir folder is the reader's to keep.
            if (!keep && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
