// Failure labs (Chapter 28).
//
// Four production failures, each runnable in a broken and a fixed state:
//
//   filtered-ann-recall     a small tenant's recall collapses when the ANN filters after the search
//   stale-generation        requests keep reading the old index after a new generation is published
//   cross-tenant-cache      one tenant is served an answer cached for another
//   orphans-after-restart   a delete after a restart leaves the document retrievable
//
// The fifth lab, a package pair that compiles but fails at run time, is the separate
// project samples/FailureLabs.VersionPair.
//
// Run:
//   dotnet run --project samples/FailureLabs -- list
//   dotnet run --project samples/FailureLabs -- cross-tenant-cache --variant broken
//   dotnet run --project samples/FailureLabs -- all --variant fixed
//
// Exit code 0: every lab kept its invariant; 1: at least one broke it; 2: usage error.

using SmartDocs.FailureLabs;

return await LabRunner.RunAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
