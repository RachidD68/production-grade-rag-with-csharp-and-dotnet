using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SmartDocs.IntegrationTests.Mcp;

/// <summary>
/// End-to-end test of the stdio MCP host (<c>samples/McpServer</c>): the server runs as a
/// child process, exactly as Claude Desktop or VS Code launch it, and a real
/// <see cref="McpClient"/> talks JSON-RPC to it over <see cref="StdioClientTransport"/>.
/// </summary>
/// <remarks>
/// The test runs the sample's built <c>McpServer.dll</c> of the same configuration
/// (<c>samples/McpServer/bin/{Configuration}/net10.0</c>), which a solution build produces.
/// When it is missing, it falls back to <c>dotnet run --project samples/McpServer</c>, which
/// builds it first (slower, same result).
/// <para>
/// It runs in its own serial collection: starting a child .NET process is heavy enough to
/// push the in-process HTTP MCP tests past their connect timeout when both run at once.
/// </para>
/// </remarks>
[Collection(McpStdioSerial.Name)]
public sealed class McpStdioServerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task The_stdio_host_lists_its_tools_and_search_returns_only_the_demo_tenants_rows()
    {
        using var cts = new CancellationTokenSource(Timeout);
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(ServerProcess()), cancellationToken: cts.Token);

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
            Arguments = File.Exists(dll)
                ? [dll]
                : ["run", "--project", project, "-c", configuration, "--no-launch-profile"],
            WorkingDirectory = project,
            ShutdownTimeout = TimeSpan.FromSeconds(10),
        };
    }
}

/// <summary>Runs the stdio host test alone (see <see cref="McpStdioServerTests"/>).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class McpStdioSerial
{
    public const string Name = "mcp-stdio";
}
