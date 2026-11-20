using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SmartDocs.IntegrationTests.Mcp;

/// <summary>
/// End-to-end test of the stdio MCP host (<c>samples/McpServer</c>): the server runs as a
/// child process, exactly as a desktop MCP client or an editor launches it, and a real
/// <see cref="McpClient"/> talks JSON-RPC to it over <see cref="StdioClientTransport"/>.
/// </summary>
/// <remarks>
/// The test runs the sample's built <c>McpServer.dll</c> of the same configuration
/// (<c>samples/McpServer/bin/{Configuration}/net10.0</c>), which a solution build produces.
/// When it is missing, or older than any source file under <c>samples/McpServer</c> or
/// <c>src</c> (a build of this test project alone does not rebuild the sample), it falls back
/// to <c>dotnet run --project samples/McpServer</c>, which builds it first (slower, same result).
/// <para>
/// It runs in its own serial collection: starting a child .NET process is heavy enough to
/// push the in-process HTTP MCP tests past their connect timeout when both run at once.
/// </para>
/// </remarks>
[Collection(McpStdioSerial.Name)]
public sealed class McpStdioServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    // The client probes with server/discover and, after DiscoverProbeTimeout (5 s by default),
    // falls back to initialize. A child process that starts slowly on a loaded machine answers
    // the probe late, the fallback then reaches a 2026-07-28 server that refuses initialize,
    // and the test fails. Waiting for the probe on the overall handshake timeout instead
    // keeps the negotiation the same on a fast machine and a slow one.
    private static readonly McpClientOptions ClientOptions = new()
    {
        DiscoverProbeTimeout = System.Threading.Timeout.InfiniteTimeSpan,
        InitializationTimeout = Timeout,
    };

    [Fact]
    public async Task The_stdio_host_lists_its_tools_and_search_returns_only_the_demo_tenants_rows()
    {
        using var cts = new CancellationTokenSource(Timeout);
        await using var client = await McpClient.CreateAsync(
            new StdioClientTransport(ServerProcess()), ClientOptions, cancellationToken: cts.Token);

        var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
        var result = await client.CallToolAsync(
            "search",
            new Dictionary<string, object?> { ["query"] = "vacation days per year", ["k"] = 5 },
            cancellationToken: cts.Token);

        Assert.Contains(tools, t => t.Name == "search");
        Assert.Contains(tools, t => t.Name == "get_chunk");
        Assert.NotEqual(true, result.IsError);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.Contains("hr-vacation", text, StringComparison.Ordinal);
        Assert.Contains("contoso-demo", text, StringComparison.Ordinal);
        // fabrikam owns a document with the same id; the stdio demo subject never sees it.
        Assert.DoesNotContain("Fabrikam employees", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"fabrikam\"", text, StringComparison.Ordinal);
    }

    private static StdioClientTransportOptions ServerProcess()
    {
        var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var framework = baseDirectory.Name;                       // net10.0
        var configuration = baseDirectory.Parent!.Name;           // Debug | Release
        var root = baseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "RAG-in-DotNet.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);

        var project = Path.Combine(root.FullName, "samples", "McpServer");
        var dll = Path.Combine(project, "bin", configuration, framework, "McpServer.dll");
        return new StdioClientTransportOptions
        {
            Name = "smartdocs-stdio",
            Command = "dotnet",
            Arguments = IsCurrent(dll, root.FullName)
                ? [dll]
                : ["run", "--project", project, "-c", configuration, "--no-launch-profile"],
            WorkingDirectory = project,
            ShutdownTimeout = TimeSpan.FromSeconds(10),
        };
    }

    // The built server is current when it exists and no source it is built from is newer.
    private static bool IsCurrent(string dll, string root)
    {
        if (!File.Exists(dll))
        {
            return false;
        }
        var builtAt = File.GetLastWriteTimeUtc(dll);
        string[] sourceRoots = [Path.Combine(root, "samples", "McpServer"), Path.Combine(root, "src")];
        return !sourceRoots
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            .Where(file => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                           file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                           file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Where(file => !IsBuildOutput(file))
            .Any(file => File.GetLastWriteTimeUtc(file) > builtAt);
    }

    private static bool IsBuildOutput(string file) =>
        file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Runs the stdio host test alone (see <see cref="McpStdioServerTests"/>).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class McpStdioSerial
{
    public const string Name = "mcp-stdio";
}
