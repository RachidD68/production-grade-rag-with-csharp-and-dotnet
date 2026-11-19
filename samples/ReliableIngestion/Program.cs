// Reliable ingestion (Chapter 5 and Chapter 25).
//
// One lifecycle, two scopes:
//
//   document   prepare -> validate -> publish -> collect, inside one generation,
//              against a durable FileDocumentRegistry (JSON Lines journal + snapshot)
//   generation Discovered -> Preparing -> Validating -> Ready -> Published -> Retired
//              -> Collected, with a compare-and-swap publish on the active pointer,
//              a rollback that re-applies GDPR erasures first, and a collect that
//              waits for the retention period
//
// The registries, the pointer and the erasure log are files under the work folder;
// the vector stores are in memory. The clock is moved by hand, so the grace and
// retention periods pass at once.
//
// Run:
//   dotnet run --project samples/ReliableIngestion
//   dotnet run --project samples/ReliableIngestion -- --dir ingestion-state   (an empty or new folder; kept)

using RagInDotNet.Samples.ReliableIngestion;

const string Usage = "usage: ReliableIngestion [--dir <empty folder>]";

string? dir = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--dir" && i + 1 < args.Length)
    {
        dir = args[++i];
    }
    else
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }
}

var keep = dir is not null;
dir ??= Path.Combine(Path.GetTempPath(), "reliable-ingestion-" + Guid.NewGuid().ToString("N")[..8]);
IngestionReport report;
try
{
    report = await ReliableIngestionDemo.RunAsync(dir).ConfigureAwait(false);
}
catch (InvalidOperationException ex) when (keep)
{
    Console.Error.WriteLine($"Refused: {ex.Message}");
    return 2;
}

foreach (var line in report.Lines)
{
    Console.WriteLine(line);
}
if (keep)
{
    Console.WriteLine($"State kept in {Path.GetFullPath(dir)}.");
}
else
{
    Directory.Delete(dir, recursive: true);
}
return 0;
