using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SmartDocs.IntegrationTests.Mcp;

/// <summary>
/// The MCP boundary end to end, over the Streamable-HTTP sample host
/// (<c>samples/Ch18_McpHttpServer</c>): each call begins its own
/// <c>RetrievalContext</c> scope from the bearer principal
/// (<c>ClaimsRetrievalScopeFactory</c>), and tool output passes <c>DisclosureGuard</c>
/// (with <c>TenantGuard</c>) over the durable registry's lock-free reader. The host
/// publishes the offline corpus for <c>contoso-demo</c> and a single <c>hr-vacation</c>
/// document, with the same id, for <c>fabrikam</c>.
/// </summary>
public sealed class McpHttpBoundaryTests : IClassFixture<McpServerSmokeTests.TestAuthFactory>
{
    private readonly McpServerSmokeTests.TestAuthFactory _factory;

    public McpHttpBoundaryTests(McpServerSmokeTests.TestAuthFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("contoso-demo", "twenty paid vacation days")]
    [InlineData("fabrikam", "Fabrikam employees accrue fifteen")]
    public async Task Search_returns_only_the_tenant_named_by_the_token(string tenant, string expected)
    {
        await using var mcp = await ConnectAsync(tenant);

        var text = TextOf(await mcp.CallToolAsync("search",
            new Dictionary<string, object?> { ["query"] = "vacation days", ["k"] = 5 }));

        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Contains($"\"tenantId\":\"{tenant}\"", text, StringComparison.Ordinal);
        var other = tenant == "fabrikam" ? "contoso-demo" : "fabrikam";
        Assert.DoesNotContain($"\"tenantId\":\"{other}\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("contoso-demo", "twenty paid vacation days")]
    [InlineData("fabrikam", "Fabrikam employees accrue fifteen")]
    public async Task Get_chunk_resolves_the_same_id_to_each_tenants_own_row(string tenant, string expected)
    {
        await using var mcp = await ConnectAsync(tenant);

        var text = TextOf(await mcp.CallToolAsync("get_chunk",
            new Dictionary<string, object?> { ["chunkId"] = "hr-vacation#0" }));

        Assert.Contains("\"found\":true", text, StringComparison.Ordinal);
        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_without_a_tenant_gets_an_error_result_and_no_evidence()
    {
        await using var mcp = await ConnectAsync(tenant: null);

        var result = await mcp.CallToolAsync("search",
            new Dictionary<string, object?> { ["query"] = "vacation days", ["k"] = 5 });

        Assert.True(result.IsError);
        var text = TextOf(result);
        Assert.Contains("Access denied", text, StringComparison.Ordinal);
        Assert.DoesNotContain("vacation days per", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ingest_stamps_the_tenant_of_the_token()
    {
        await using var mcp = await ConnectAsync("fabrikam");

        var text = TextOf(await mcp.CallToolAsync("ingest",
            new Dictionary<string, object?> { ["content"] = "A new travel policy.", ["silo"] = "hr-policies" }));

        Assert.Contains("\"tenantId\":\"fabrikam\"", text, StringComparison.Ordinal);
    }

    private async Task<McpClient> ConnectAsync(string? tenant)
    {
        var httpClient = _factory.CreateClient();
        httpClient.BaseAddress = new Uri(httpClient.BaseAddress!, "/");
        httpClient.DefaultRequestHeaders.Add(McpServerSmokeTests.TenantHeader, tenant ?? McpServerSmokeTests.NoTenant);

        return await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(httpClient.BaseAddress!, "mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                },
                httpClient,
                loggerFactory: null,
                ownsHttpClient: true));
    }

    private static string TextOf(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
