// Chapter 18 — Model Context Protocol — stdio MCP server (dev).
//
// A runnable, OFFLINE Model Context Protocol server that exposes the SmartDocs
// retrieval pipeline as MCP tools and resources over the stdio transport — the
// transport Claude Desktop, VS Code, and Cursor use to launch a local server.
//
// Tools (constructor-DI instance classes, discovered via WithToolsFromAssembly):
//   search             top-K vector search (read-only)
//   search_and_rerank  retrieve-broadly, rerank-precisely (read-only, default)
//   graph_search       LazyGraphRAG subgraph summaries (read-only)
//   get_chunk          by-id chunk lookup, tenant-qualified (read-only)
//   ingest             WRITE tool — queues content for the caller's tenant
// Resource template:
//   smartdocs://chunk/{id}   chunk text by id, tenant-qualified
//
// Authorization: every tool call and resource read runs in its own RetrievalContext
// scope (WithSmartDocsRetrievalScope). stdio has no authenticated principal, so the
// scope comes from DemoRetrievalScopeFactory: a fixed demo subject whose entitlements
// and active generation are re-read on EVERY call. Tool output passes the full
// DisclosureGuard (with TenantGuard) over an in-memory document registry. The HTTP
// host builds the scope from the bearer token instead.
//
// CRITICAL (stdio): stdout is the JSON-RPC wire. ALL logging goes to stderr —
// a single stray Console.WriteLine on stdout corrupts the protocol.
//
// Run (the host blocks on stdin — that is expected for a stdio server):
//   dotnet run --project samples/Ch18_McpServer
// See README.md for the Claude Desktop / VS Code MCP config block.

using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RagInDotNet.Samples.Ch18_McpServer;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Mcp;

var builder = Host.CreateApplicationBuilder(args);

// stdout is the JSON-RPC channel on stdio: route every log line to stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// The offline corpus, published into an in-memory document registry (the ownership index).
var registry = new InMemoryDocumentRegistry();
builder.Services.AddSmartDocsOfflinePipeline(registry);

// The demo subject's entitlements: full clearance, no office / silo scope, no groups.
// Revoke or Disable them here and the next call sees it (within the guard's TTL).
var entitlements = new InMemoryEntitlementSource();
entitlements.Set(SmartDocsComposition.DemoTenant, "demo-user",
    new Entitlements(new SecurityContext("Confidential"), ImmutableHashSet<string>.Empty));
builder.Services.AddSmartDocsDisclosureGuards(entitlements, registry);

// stdio has no authenticated principal: a fixed demo subject, resolved per call.
builder.Services.AddSingleton<IRetrievalScopeFactory>(sp => new DemoRetrievalScopeFactory(
    entitlements, sp.GetRequiredService<IActiveGenerationPointer>(), SmartDocsComposition.DemoTenant, "demo-user"));

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithSmartDocsRetrievalScope()
    .WithToolsFromAssembly(typeof(SearchTool).Assembly)
    .WithResources<ChunkResource>();

await builder.Build().RunAsync().ConfigureAwait(false);
