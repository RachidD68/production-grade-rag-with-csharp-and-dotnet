// Contextual-retrieval ladder (Chapter 6).
//
// Four rungs over a separate 12-document synthetic Contoso corpus, measured at
// passage level (document id + section path) against a 48-case gold set:
//
//   1. plain chunks, dense retrieval;
//   2. contextual embeddings (the chunk is embedded with its context);
//   3. plus contextual BM25, fused with RRF (k = 60);
//   4. plus a reranker over the top 20.
//
// Offline (the default) every model is a labelled stand-in: a bag-of-words
// hashing embedder, a document-header contextualizer (title + section path; an
// offline proxy for an LLM-written context) and a lexical-overlap reranker. The
// numbers are a SmartDocs measurement, not a reproduction of Anthropic's result.
//
// Run:
//   dotnet run --project samples/ContextualRetrievalDemo
//   dotnet run --project samples/ContextualRetrievalDemo -- --out ladder-out
//   dotnet run --project samples/ContextualRetrievalDemo -- --contextualizer configured
//     (ContextualChunker + LlmRerank over Ollama: OLLAMA_ENDPOINT, OLLAMA_CHAT_MODEL)
//   dotnet run --project samples/ContextualRetrievalDemo -- --write-data <repository root>
//     (re-renders data/ladder/corpus, the gold set and its manifest from LadderCorpusTemplate)

using Microsoft.Extensions.AI;
using OllamaSharp;
using RagInDotNet.Samples.ContextualRetrievalDemo;

const string Usage =
    "usage: ContextualRetrievalDemo [--contextualizer offline|configured] [--out <dir>] | --write-data <repository root>";

var mode = ContextualizerMode.Offline;
string? outDir = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--write-data" when i + 1 < args.Length:
            var written = LadderCorpusTemplate.WriteAll(LadderPaths.InRepository(args[++i]), DateOnly.FromDateTime(DateTime.UtcNow));
            Console.WriteLine($"Wrote {written.CaseCount} cases; corpus {written.CorpusFingerprint}.");
            return 0;
        case "--contextualizer" when i + 1 < args.Length && args[i + 1] is "offline" or "configured":
            mode = args[++i] == "configured" ? ContextualizerMode.Configured : ContextualizerMode.Offline;
            break;
        case "--out" when i + 1 < args.Length:
            outDir = args[++i];
            break;
        default:
            Console.Error.WriteLine(Usage);
            return 2;
    }
}

LadderDataSet data;
try
{
    data = LadderDataSet.Load(LadderPaths.NextToApp());
}
catch (LadderDataException ex)
{
    Console.Error.WriteLine($"Refused: {ex.Message}");
    return 2;
}

IChatClient? chat = null;
string? chatLabel = null;
if (mode == ContextualizerMode.Configured)
{
    var endpoint = new Uri(Environment.GetEnvironmentVariable("OLLAMA_ENDPOINT") ?? "http://localhost:11434");
    var model = Environment.GetEnvironmentVariable("OLLAMA_CHAT_MODEL") ?? "llama3.2";
    if (!await IsReachableAsync(endpoint).ConfigureAwait(false))
    {
        Console.Error.WriteLine($"Refused: --contextualizer configured needs a chat model, and Ollama is not reachable at {endpoint}.");
        Console.Error.WriteLine("Run without --contextualizer for the offline ladder.");
        return 2;
    }
    chat = new OllamaApiClient(endpoint, model);
    chatLabel = $"Ollama {model}";
}

var report = await ContextualLadder.RunAsync(
    data, new LadderOptions { Mode = mode, Chat = chat, ChatLabel = chatLabel, OutputDirectory = outDir }).ConfigureAwait(false);

Console.WriteLine(report.ToMarkdown());
if (outDir is not null)
{
    Console.WriteLine($"Run records and ladder-report.md written to {Path.GetFullPath(outDir)}.");
}
(chat as IDisposable)?.Dispose();
return 0;

static async Task<bool> IsReachableAsync(Uri endpoint)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    try
    {
        using var response = await http.GetAsync(endpoint).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }
    catch (HttpRequestException)
    {
        return false;
    }
    catch (TaskCanceledException)
    {
        return false;
    }
}
