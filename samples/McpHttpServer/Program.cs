// Chapter 18 — Model Context Protocol — Streamable HTTP MCP server (prod).
//
// The production sibling of the stdio server (samples/Ch18_McpServer): the same
// SmartDocs pipeline and the same tools, exposed over the Streamable HTTP
// transport at a single /mcp endpoint, behind JWT bearer authentication.
//
// Key differences from the stdio host:
//   * Authentication — JWT bearer (OAuth 2.0 Resource-Server model). The MCP
//     endpoint requires an authenticated principal: MapMcp().RequireAuthorization().
//   * Retrieval context — every tool call and resource read begins its own scope
//     from ClaimsRetrievalScopeFactory: the tenant ('tid') and the subject come from
//     the token, the entitlements from the composition's source, and the active
//     generation is pinned once per call. A token without a tenant gets an error
//     result and the tool never runs.
//   * Disclosure — tool output passes DisclosureGuard (with TenantGuard) over a
//     FileDocumentRegistryReader: the lock-free reader of the durable registry.
//   * Transport — WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless).
//     Stateless is the spec default since MCP 2026-07-28 (no Mcp-Session-Id, no
//     standalone GET stream). Switch to Stateful only when the server must push
//     list-changed / resource-updated notifications over a subscriptions/listen
//     stream; StatefulForInitializeClients keeps a session only for clients that
//     still speak the pre-2026 initialize handshake.
//
// MapMcp() is the line the chapter's listing omits — without it there is no
// /mcp endpoint to route requests to.
//
// Run:
//   dotnet run --project samples/Ch18_McpHttpServer
// Configure Mcp:Authority / Mcp:Audience (appsettings or env) to point at your
// OAuth authorization server. Mcp:EntitlementsFile switches the entitlement source
// from the token's claims to a revocable server-side file.

using Microsoft.AspNetCore.Authentication.JwtBearer;
using ModelContextProtocol.AspNetCore;
using RagInDotNet.Samples.Ch18_McpServer; // shared offline pipeline (linked)
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Mcp;
using SmartDocs.Security.Authorization;

var builder = WebApplication.CreateBuilder(args);

// The durable registry. The sample is its own ingestion writer: it publishes the
// offline corpus into a fresh directory, closes the writer, then serves from the
// lock-free reader. In production the reindex job is the single writer and this
// host opens only the reader over the job's directory.
var registryRoot = builder.Configuration["Mcp:RegistryRoot"] ?? Path.Combine(Path.GetTempPath(), "smartdocs-ch18-mcp");
var registryDirectory = Path.Combine(registryRoot, Guid.NewGuid().ToString("N"));
await using (var writer = await FileDocumentRegistry.OpenWriterAsync(registryDirectory).ConfigureAwait(false))
{
    // The same offline SmartDocs pipeline the stdio host uses (dev/prod parity).
    builder.Services.AddSmartDocsOfflinePipeline(writer);
}
var registry = await FileDocumentRegistryReader.OpenAsync(registryDirectory).ConfigureAwait(false);
builder.Services.AddSingleton(_ => registry); // created by a factory, so the host disposes it

// Entitlements: from the token by default (revocation SLA = token lifetime), or from a
// server-side file that is re-read on change (SLA = file reload + the guard's TTL).
var httpContext = new HttpContextAccessor();
builder.Services.AddSingleton<IHttpContextAccessor>(httpContext);
var claims = new ClaimsRetrievalContextOptions();
IEntitlementSource entitlements = builder.Configuration["Mcp:EntitlementsFile"] is { Length: > 0 } file
    ? FileEntitlementSource.Open(file)
    : new ClaimsEntitlementSource(() => httpContext.HttpContext?.User, claims);
builder.Services.AddSmartDocsDisclosureGuards(entitlements, registry);

// One retrieval scope per tool call, from the authenticated principal.
builder.Services.AddSingleton<IRetrievalScopeFactory>(sp =>
    new ClaimsRetrievalScopeFactory(entitlements, sp.GetRequiredService<IActiveGenerationPointer>(), claims));

// JWT bearer: the MCP server acts as an OAuth 2.0 Resource Server. Authority +
// Audience point at the authorization server that issues the access tokens.
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.Authority = builder.Configuration["Mcp:Authority"];
        o.Audience = builder.Configuration["Mcp:Audience"];
    });
builder.Services.AddAuthorization();

builder.Services
    .AddMcpServer()
    .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless) // Stateful only for subscriptions/listen
    .WithSmartDocsRetrievalScope()
    .WithToolsFromAssembly(typeof(SearchTool).Assembly)
    .WithResources<ChunkResource>();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

// Single /mcp endpoint, gated behind authentication. MapMcp() is the line the
// chapter's listing omits; the explicit "/mcp" pattern pins the conventional
// endpoint path (the default is the app root).
app.MapMcp("/mcp").RequireAuthorization();

await app.RunAsync().ConfigureAwait(false);

/// <summary>
/// Exposed so the integration smoke test can host this server in-process with
/// <c>WebApplicationFactory&lt;Program&gt;</c>.
/// </summary>
public partial class Program;
