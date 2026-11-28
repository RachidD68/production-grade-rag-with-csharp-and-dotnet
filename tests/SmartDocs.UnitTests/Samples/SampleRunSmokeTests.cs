using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The sample run gate: every sample that can run without a live service is started
/// as a child process, from the build output of the solution, and checked for its exit
/// code and the lines its chapter prints. Console samples run to the end; the two web
/// hosts are started on a free port, probed over HTTP and stopped; the two stdio MCP
/// servers answer an <c>initialize</c> and a <c>tools/list</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each run gets <c>OLLAMA_ENDPOINT=http://127.0.0.1:9</c> (a closed port),
/// <c>SmartDocs__Llm__Provider=Offline</c> for the samples built on <c>AddSmartDocsCore</c>, and no Azure,
/// Cohere, Qdrant or Foundry settings, so a developer machine with a local Ollama runs
/// the same offline path as CI.
/// </para>
/// <para>
/// Not in the sweep, because they need a live service to do anything:
/// <c>EmbeddingBenchmarks</c> (Ollama embedding models; without them it refuses
/// and exits 2) and <c>FailureLabs.VersionPair</c>
/// (outside the solution; <c>VersionPairLabTests</c> runs it under <c>RUN_BUILD_LABS=1</c>).
/// Samples whose live legs are optional (VectorDbComparison, RerankingEval, SafetyEval,
/// SecureAzureRag, ChunkingPlayground, HelloWorldRag, SkToMafMigration) run their
/// offline path here.
/// </para>
/// <para>
/// The tests carry <c>Category=SampleRun</c>: CI runs them in their own step, after the
/// solution build, and excludes them from the main test step. They read each sample's
/// own <c>bin/{Configuration}/net10.0</c> folder, so build the solution first.
/// </para>
/// </remarks>
[Trait("Category", "SampleRun")]
public sealed partial class SampleRunSmokeTests
{
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(3);

    private static readonly string[] OnlineSettings =
    [
        "CH07_USE_OLLAMA", "CH08_USE_OLLAMA", "RUN_QDRANT_INTEGRATION", "COHERE_API_KEY",
        "AZURE_AI_FOUNDRY_ENDPOINT", "AZURE_OPENAI_ENDPOINT", "AZURE_SEARCH_ENDPOINT", "AZURE_SEARCH_API_KEY",
        "AZURE_SEARCH_INDEX", "AZURE_CONTENT_SAFETY_ENDPOINT", "AZURE_CLIENT_ID",
    ];

    /// <summary>Console samples: (folder, arguments, a line the output must contain).</summary>
    public static TheoryData<string, string[], string> ConsoleSamples => new()
    {
        { "AuthorizationBoundaries", [], "security incidents raised: 3 (tenant-leak-prevented)" },
        { "AzureAiSearchAgent", [], "Question: How does Contoso's RAG pipeline use Azure AI Search?" },
        { "ChatMessageInjector", [], "[2] Hand-built session preamble" },
        { "ChunkingPlayground", [], "Running the offline strategies only" },
        { "ContextualRetrievalDemo", [], "## SmartDocs measurement (offline proxy), not a reproduction" },
        { "DriftAdapterMigration", [], "=== Drift-Adapter Migration" },
        { "FailureLabs", ["all", "--variant", "fixed"], "result: HOLDS" },
        { "GroundTruthEval", [], "10/10 item-checks passed" },
        { "HelloWorldRag", [], "=== Answer ===" },
        { "IndexingStrategies", [], "Embedder: deterministic bag-of-words (offline)" },
        { "LazyGraphRagDemo", [], "=== GraphRAG, eager and lazy, over one graph ===" },
        { "MeaiEvaluation", [], "--- Layer 1: NLP BLEU (deterministic, no LLM) ---" },
        { "MeasuredBaseline", [], "Gate: **pass** (exit 0)." },
        { "MultiAgentOrchestration", [], "invoke_agent writer" },
        { "ReliableIngestion", [], "history of g-20261119-002: Discovered -> Preparing -> Validating -> Ready -> Published -> Retired -> Collected" },
        { "RerankingEval", [], "Embedder: deterministic bag-of-words (offline)" },
        { "RetrieverEval", [], "Embedder: deterministic bag-of-words (offline)" },
        { "SafetyEval", [], "--- Part 1: injection-robustness canary (offline) ---" },
        { "SecureAzureRag", [], "Offline mode: printed the secure-config pattern above. Exiting 0." },
        { "SkToMafMigration", [], "=== Answer (MAF) ===" },
        { "VectorDbComparison", [], "[Qdrant] Skipped" },
        { "VectorlessRetrieval", [], "=== Vectorless Retrieval" },
    };

    [Theory]
    [MemberData(nameof(ConsoleSamples))]
    public async Task Console_sample_runs_offline_and_exits_0(string sample, string[] args, string expected)
    {
        var run = await RunToEndAsync(sample, args);

        Assert.True(run.ExitCode == 0, $"{sample}: expected exit 0, got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.Contains(expected, run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HumanInTheLoopApproval_runs_every_approval_outcome_offline()
    {
        var run = await RunToEndAsync("HumanInTheLoopApproval", []);

        Assert.True(run.ExitCode == 0, $"Expected exit 0, got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.StartsWith("=== Human-in-the-loop tool approval", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requested for tag_document -> APPROVED by a person", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requested for delete_document -> DENIED by a person", run.Output, StringComparison.Ordinal);
        Assert.Contains("approval requests: 1 (left unanswered)", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"delete_document\s+0", run.Output);
        Assert.Contains("All approval outcomes as expected.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrustByDesign_erases_across_generations_and_signs_the_receipt_offline()
    {
        var run = await RunToEndAsync("TrustByDesign", []);

        Assert.True(run.ExitCode == 0, $"Expected exit 0, got {run.ExitCode}.\n{run.Output}\n{run.Error}");
        Assert.StartsWith("=== Trust by Design ===", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"index-generations\s+erased 3\s+remaining 0\s+verified True", run.Output);
        Assert.Matches(@"agent-sessions\s+erased 2\s+remaining 0\s+verified True", run.Output);
        Assert.Contains("--- Rollback ---", run.Output, StringComparison.Ordinal);
        Assert.Contains("--- Signed erasure receipt ---", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("verified False", run.Output, StringComparison.Ordinal);
        Assert.EndsWith("Done.", run.Output.TrimEnd(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AotMcpServer", "search")]
    [InlineData("McpServer", "get_chunk")]
    public async Task Stdio_mcp_server_answers_initialize_and_lists_its_tools(string sample, string tool)
    {
        using var process = Start(sample, []);
        try
        {
            using var timeout = new CancellationTokenSource(RunTimeout);
            var stdin = process.StandardInput;
            await stdin.WriteLineAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"sample-smoke","version":"1.0"}}}""");
            await stdin.FlushAsync(timeout.Token);
            var initialized = await ReadResponseAsync(process, id: 1, timeout.Token);
            Assert.Contains("\"serverInfo\"", initialized, StringComparison.Ordinal);

            await stdin.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await stdin.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
            await stdin.FlushAsync(timeout.Token);
            var tools = await ReadResponseAsync(process, id: 2, timeout.Token);
            Assert.Contains($"\"name\":\"{tool}\"", tools, StringComparison.Ordinal);

            stdin.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            Stop(process);
        }
    }

    [Fact]
    public async Task VerticalSliceVariant_serves_health_and_an_offline_answer()
    {
        await using var host = await WebHost.StartAsync("VerticalSliceVariant");

        using var health = await host.Http.GetAsync(new Uri(host.BaseAddress, "/health"));
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        using var ask = await host.Http.PostAsJsonAsync(new Uri(host.BaseAddress, "/api/ask"), new { question = "How many vacation days do employees get?" });
        var body = await ask.Content.ReadAsStringAsync();
        Assert.True(ask.StatusCode == HttpStatusCode.OK, $"POST /api/ask returned {(int)ask.StatusCode}: {body}");
        Assert.Contains("\"answer\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpHttpServer_starts_and_refuses_an_anonymous_mcp_call()
    {
        await using var host = await WebHost.StartAsync("McpHttpServer");

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.BaseAddress, "/mcp"))
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await host.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<string> ReadResponseAsync(Process process, int id, CancellationToken cancellationToken)
    {
        var marker = $"\"id\":{id}";
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                return line;
            }
        }
        throw new InvalidOperationException($"The server closed its output before answering request {id}.");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunToEndAsync(string sample, string[] args)
    {
        using var process = Start(sample, args);
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(RunTimeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            throw new TimeoutException($"{sample} did not finish within {RunTimeout}.");
        }
        return (process.ExitCode, await output, await error);
    }

    private static Process Start(string sample, string[] args, Dictionary<string, string>? environment = null)
    {
        var dll = SampleAssembly(sample);
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(dll)!,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        // The offline path, whatever runs on this machine.
        start.Environment["OLLAMA_ENDPOINT"] = "http://127.0.0.1:9";
        start.Environment["SmartDocs__Llm__Provider"] = "Offline";
        foreach (var name in OnlineSettings)
        {
            start.Environment.Remove(name);
        }
        foreach (var (name, value) in environment ?? [])
        {
            start.Environment[name] = value;
        }
        return Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(TimeSpan.FromSeconds(10));
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    /// <summary>The sample's own build output (the configuration of this test run), else a copy next to the tests.</summary>
    private static string SampleAssembly(string sample)
    {
        var testDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var framework = testDir.Name;
        var configuration = testDir.Parent?.Name ?? "Debug";
        var own = Path.Combine(RepoRoot(), "samples", sample, "bin", configuration, framework, sample + ".dll");
        if (File.Exists(own))
        {
            return own;
        }
        var copy = Path.Combine(AppContext.BaseDirectory, sample + ".dll");
        Assert.True(File.Exists(copy), $"{sample}.dll was not found at {own}: build the solution ({configuration}) before the sample run gate.");
        return copy;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RAG-in-DotNet.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("RAG-in-DotNet.slnx not found above the test output.");
    }

    [GeneratedRegex(@"Now listening on: (?<url>http://\S+)")]
    private static partial Regex ListeningOn();

    /// <summary>A web sample started on a free loopback port, stopped on dispose.</summary>
    private sealed class WebHost : IAsyncDisposable
    {
        private readonly Process _process;

        private WebHost(Process process, Uri baseAddress)
        {
            _process = process;
            BaseAddress = baseAddress;
        }

        public Uri BaseAddress { get; }

        public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromMinutes(1) };

        public static async Task<WebHost> StartAsync(string sample)
        {
            var process = Start(sample, ["--urls", "http://127.0.0.1:0"], new Dictionary<string, string>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information",
            });
            process.StandardInput.Close();
            // Drain stderr from the start: a host that writes more than a pipe buffer to it
            // before "Now listening" would otherwise block while stdout is being read.
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var seen = new StringBuilder();
            using var timeout = new CancellationTokenSource(RunTimeout);
            try
            {
                while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    seen.AppendLine(line);
                    if (ListeningOn().Match(line) is { Success: true } match)
                    {
                        // Keep draining stdout too, so the host never blocks on a full pipe.
                        _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                        return new WebHost(process, new Uri(match.Groups["url"].Value));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Reported below.
            }
            Stop(process);
            string stderr;
            try
            {
                stderr = await error.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (TimeoutException)
            {
                stderr = "(stderr still open after the host was stopped)";
            }
            process.Dispose();
            throw new InvalidOperationException($"{sample} did not report a listening address.\n{seen}\n{stderr}");
        }

        public ValueTask DisposeAsync()
        {
            Http.Dispose();
            Stop(_process);
            _process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
