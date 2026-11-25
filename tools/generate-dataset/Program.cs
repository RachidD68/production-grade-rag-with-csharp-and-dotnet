// generate-dataset
//
// Produces the synthetic Contoso SmartDocs corpus used throughout the book.
// Deterministic by seed: identical seed -> byte-identical files.
//
// Usage:
//   dotnet run -- [--small] [--large] [--seed 42] [--output ../../data]
//
// Defaults: --small, seed 42, output ../../data (resolved against CWD).
//
// --small    300 documents across 6 silos (HR, Tech, Finance, Legal, Product,
//            Release Notes & Tickets). Fits on a laptop. Phase 0 deliverable.
// --large    5,000 documents across the same 6 silos (HR 667, Tech 2,000, Finance 500,
//            Legal 833, Product 500, Release Notes & Tickets 500), same generators,
//            four-digit file names. Default output ../../data-large, so the committed
//            300-document corpus in ../../data is never overwritten. A load corpus for
//            tools/SmartDocs.LoadTest and the reindex tool, not an eval gold set.

using RagInDotNet.Tools.GenerateDataset;

var size = DatasetSize.Small;
int seed = 42;
string? output = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--small":
            size = DatasetSize.Small;
            break;
        case "--large":
            size = DatasetSize.Large;
            break;
        case "--seed" when i + 1 < args.Length:
            seed = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            break;
        case "--output" when i + 1 < args.Length:
            output = args[++i];
            break;
        case "-h" or "--help":
            PrintHelp();
            return 0;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            PrintHelp();
            return 2;
    }
}

var outputDir = new DirectoryInfo(output ?? Path.Combine("..", "..", size == DatasetSize.Large ? "data-large" : "data"));
return DatasetGenerator.Run(seed, outputDir, size);

static void PrintHelp()
{
    Console.WriteLine("generate-dataset — synthetic Contoso SmartDocs corpus");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --small           Produce the 300-doc dataset (default).");
    Console.WriteLine("  --large           Produce the 5,000-doc load corpus (default output: ../../data-large).");
    Console.WriteLine("  --seed <int>      Random seed (default: 42).");
    Console.WriteLine("  --output <path>   Output directory (default: ../../data, or ../../data-large with --large).");
    Console.WriteLine("  -h, --help        Show this help.");
}
