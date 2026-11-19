// tools/eval-runner — the offline RAG eval gate.
//
// Runs the 40-case SmartDocs HR gold set (data/eval-sets/smartdocs-hr.jsonl, pinned
// by smartdocs-hr.manifest.json; corpus in EvalCorpus.cs) through two paths
// and prints every metric, with a confidence interval where it matters:
//
//   1. Reference-answer support (a harness check): retrieve, then grade the
//      hand-written reference answer against the retrieved passages. No
//      generation happens; the number tracks retrieval coverage.
//   2. Real answers: question -> retrieval -> prompt -> generation through the
//      SmartDocs RagPipeline, then grade the GENERATED answer against the sources
//      the pipeline used, and for correctness against the case's reference
//      answer (token F1 plus a number-consistency check). Reports answer rate
//      (empty answers, refusals and errors count as unanswered), faithfulness,
//      correctness, and whether the answer cites a gold document.
//
// Retrieval is always the offline dense retriever over SmartDocs.Core's
// HashingEmbeddingGenerator. The generator and the faithfulness judge are selectable:
//   --generator offline     SmartDocs.Core's OfflineExtractiveChatClient (no model, no key) — CI
//   --generator configured  the IChatClient AddSmartDocsCore registers from the
//                           SmartDocs:Llm configuration (env vars / --config file)
//   --judge offline|configured   word-overlap stand-in, or the configured model
//
// Every case is recorded as a SmartDocs.Evaluation.Runs.EvalCaseRecord with an
// outcome (pass, fail, unscored, judge error); --record <file.jsonl> writes the
// run as JSON Lines while it happens.
//
// With --gate (or --baseline) it compares the run case by case against a schema 4
// baseline keyed by case id (PairedComparer + PairedGate), and fails closed: a
// missing, mismatched or malformed baseline, a case in only one of the two runs,
// or a judge error exits 2. A regression exits 1.
//
// Report only:            dotnet run --project tools/eval-runner -c Release
// PR / deploy gate:       dotnet run --project tools/eval-runner -c Release -- --gate
// Re-baseline (review the diff, then commit eval-baseline.json):
//                         dotnet run --project tools/eval-runner -c Release -- --write-baseline eval-baseline.json
// Real model, own baseline:
//                         dotnet run --project tools/eval-runner -c Release -- --generator configured
//                             --judge configured --baseline eval-baseline.configured.json --bootstrap-baseline
//
// Wired into CI by the eval-gate job in .github/workflows/ci.yml (every pull
// request, offline generator) and by deploy-prod.yml before a deployment.

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.DependencyInjection;

if (!EvalOptions.TryParse(args, out var options, out var parseError))
{
    Console.Error.WriteLine(parseError);
    Console.Error.WriteLine(EvalOptions.Usage);
    return ExitCodes.Invalid;
}

ServiceProvider? provider = null;
try
{
    string? configuredName = null;
    IChatClient? configured = null;
    if (options.Generator == ClientKind.Configured || options.Judge == ClientKind.Configured)
    {
        var builder = new ConfigurationBuilder();
        if (options.ConfigPath is not null)
        {
            builder.AddJsonFile(Path.GetFullPath(options.ConfigPath), optional: false);
        }
        var configuration = builder.AddEnvironmentVariables().Build();
        var services = new ServiceCollection();
        services.AddSmartDocsCore(configuration);
        provider = services.BuildServiceProvider();
        var llm = provider.GetRequiredService<IOptions<LlmClientOptions>>().Value;
        configured = provider.GetRequiredService<IChatClient>();
        configuredName = $"configured:{llm.Provider}/{llm.ChatModel}";
    }

    var offline = EvalClients.Offline();
    var clients = new EvalClients(
        options.Generator == ClientKind.Configured ? configured! : offline.Generator,
        options.Generator == ClientKind.Configured ? configuredName! : offline.GeneratorName,
        options.Judge == ClientKind.Configured ? configured! : offline.Judge,
        options.Judge == ClientKind.Configured ? configuredName! : offline.JudgeName);

    return await EvalCommand.RunAsync(options, clients, Console.Out, Console.Error);
}
catch (OptionsValidationException ex)
{
    Console.Error.WriteLine($"Invalid SmartDocs:Llm configuration: {ex.Message}");
    return ExitCodes.Invalid;
}
finally
{
    if (provider is not null)
    {
        await provider.DisposeAsync();
    }
}
