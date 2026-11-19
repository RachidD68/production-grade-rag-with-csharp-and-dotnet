extern alias McpHttp;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace SmartDocs.IntegrationTests.Mcp;

/// <summary>
/// Offline smoke test for the Streamable-HTTP MCP server
/// (<c>samples/Ch18_McpHttpServer</c>). It boots the host in-process with
/// <see cref="WebApplicationFactory{TEntryPoint}"/>, replaces JWT bearer with an
/// always-authenticated TEST scheme (no real token), connects a real
/// <see cref="McpClient"/> over the in-memory <see cref="HttpClient"/>, and runs
/// MCP <c>server/discover</c> + <c>tools/list</c> (spec 2026-07-28: no session,
/// no initialize handshake) — asserting the server identity came back from
/// discovery and that the full tool set the chapter promises is advertised.
/// <para>
/// The factory entry point is the HTTP sample's <c>Program</c> (exposed via
/// <c>public partial class Program;</c>). Because both the sample and
/// <c>SmartDocs.Api</c> synthesize a global <c>Program</c>, the sample is
/// referenced through the <c>McpHttp</c> extern alias to disambiguate.
/// </para>
/// </summary>
public sealed class McpServerSmokeTests : IClassFixture<McpServerSmokeTests.TestAuthFactory>
{
    /// <summary>Request header the test scheme reads the principal's <c>tid</c> claim from.</summary>
    public const string TenantHeader = "X-Test-Tenant";

    /// <summary>A <see cref="TenantHeader"/> value that issues a principal with no tenant claim.</summary>
    public const string NoTenant = "(none)";

    /// <summary>The tenant the test principal belongs to when no header is sent.</summary>
    public const string DefaultTenant = "contoso-demo";

    private readonly TestAuthFactory _factory;

    public McpServerSmokeTests(TestAuthFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Discover_and_tools_list_advertise_the_full_tool_set()
    {
        var httpClient = _factory.CreateClient();
        httpClient.BaseAddress = new Uri(httpClient.BaseAddress!, "/");

        await using var mcp = await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(httpClient.BaseAddress!, "mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                },
                httpClient,
                loggerFactory: null,
                ownsHttpClient: false));

        // A discovery-only bootstrap still identifies the server: the SDK fills
        // ServerInfo from the server/discover reply, not from an initialize session.
        Assert.NotNull(mcp.ServerInfo);

        var tools = await mcp.ListToolsAsync();
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("search", names);
        Assert.Contains("search_and_rerank", names);
        Assert.Contains("graph_search", names);
        Assert.Contains("get_chunk", names);
        Assert.Contains("ingest", names);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("search_and_rerank")]
    public async Task Search_tools_resolve_from_the_host_container_and_return_hits(string toolName)
    {
        // The SDK activates SearchTool per call from the host's DI container, so
        // this proves the composition provides every constructor dependency
        // (embedding service, vector store, reranker, context accessor, guard) and
        // that the per-call retrieval scope is begun from the bearer principal.
        var httpClient = _factory.CreateClient();
        httpClient.BaseAddress = new Uri(httpClient.BaseAddress!, "/");

        await using var mcp = await McpClient.CreateAsync(
            new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = new Uri(httpClient.BaseAddress!, "mcp"),
                    TransportMode = HttpTransportMode.StreamableHttp,
                },
                httpClient,
                loggerFactory: null,
                ownsHttpClient: false));

        var result = await mcp.CallToolAsync(
            toolName,
            new Dictionary<string, object?> { ["query"] = "vacation days", ["k"] = 3 });

        Assert.NotEqual(true, result.IsError);
        var text = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        Assert.Contains("hr-vacation", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Hosts the HTTP MCP sample with an always-authenticated test auth scheme so
    /// the smoke test exercises the <c>MapMcp().RequireAuthorization()</c> path
    /// without a real OAuth server or JWT.
    /// </summary>
    public sealed class TestAuthFactory : WebApplicationFactory<McpHttp::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
            builder.ConfigureServices(services =>
            {
                // Replace whatever authentication the sample registered with a
                // single always-on test scheme that issues a Confidential
                // principal of a tenant (the tid claim the retrieval scope reads),
                // so RequireAuthorization() passes deterministically.
                services.AddAuthentication(TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.AddAuthorization(options =>
                {
                    options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(
                        TestAuthHandler.SchemeName).RequireAuthenticatedUser().Build();
                });
            });
        }
    }

    /// <summary>
    /// Always-authenticated test handler — issues a Confidential principal (<c>sub</c>
    /// <c>test-user</c>) of the tenant named by <see cref="TenantHeader"/>
    /// (<see cref="DefaultTenant"/> when absent; no <c>tid</c> claim for <see cref="NoTenant"/>).
    /// </summary>
    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "Test";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var tenant = Request.Headers.TryGetValue(TenantHeader, out var header) && header.Count > 0
                ? header[0]
                : DefaultTenant;
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, "test-user"),
                new(ClaimTypes.NameIdentifier, "test-user"),
                new("clearance", "Confidential"),
            };
            if (!string.Equals(tenant, NoTenant, StringComparison.Ordinal))
            {
                claims.Add(new Claim("tid", tenant!));
            }
            var identity = new ClaimsIdentity(claims, SchemeName);
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
