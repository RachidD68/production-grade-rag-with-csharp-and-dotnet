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

return await ReliableIngestionProgram.RunAsync(args, Console.Out, Console.Error, Path.GetTempPath()).ConfigureAwait(false);
