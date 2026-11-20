# Ch18 — SmartDocs MCP Server (stdio)

A runnable, **offline** Model Context Protocol server that exposes the SmartDocs
retrieval pipeline as MCP tools and a resource over the **stdio** transport — the
transport Claude Desktop, VS Code, and Cursor use to launch a local server.

Everything is deterministic and key-free: an FNV bag-of-words embedder, a
~180-chunk HR/policy corpus **published** (prepare → validate → publish) into one
index generation (an in-memory generation registry, its in-memory physical index and an
in-memory document registry), a no-op reranker, and a LazyGraphRAG retriever over an
in-memory graph. The tools read through the authorized reader path
(`AddSmartDocsAuthorizedRetrieval`: `AuthorizedVectorStore` → `GenerationRoutingVectorStore`
→ the physical index the call was pinned to), so a later generation cutover is safe.

## Tools and resources

| Name | Kind | Notes |
|------|------|-------|
| `search` | tool (read-only) | Top-K vector search. |
| `search_and_rerank` | tool (read-only) | Retrieve broadly, rerank precisely — the default. |
| `graph_search` | tool (read-only) | LazyGraphRAG subgraph summaries. The sample graph holds **only `contoso-demo` content** (its `Public` rows). |
| `get_chunk` | tool (read-only) | By-id chunk lookup, tenant-qualified: `(tenant, chunk id, published version)`. |
| `ingest` | tool (**WRITE**) | Queues content for the caller's tenant; widens the security surface. Flagged `ReadOnly = false`. |
| `smartdocs://chunk/{id}` | resource template | Chunk text by id, tenant-qualified like `get_chunk`. |

## The boundary

Every tool call and resource read runs in its **own `RetrievalContext` scope**,
begun by `WithSmartDocsRetrievalScope()` from the host's `IRetrievalScopeFactory`.
stdio has no authenticated principal, so this host registers
`DemoRetrievalScopeFactory`: a fixed demo subject (`contoso-demo` / `demo-user`)
whose entitlements and active generation are re-read on **every** call, so a
revocation or a publish is seen by the next call. A call without a context is
denied.

Tool output then passes the full `DisclosureGuard`, composed with `TenantGuard`
over the in-memory document registry, at the `McpTool` boundary: entitlements
re-read (revocation SLA = the guard's 30 s TTL), tenant / clearance / scope / group
classified, ownership checked against the registry (never against the row's own
payload), and any row whose version is not the published one dropped. `search`
pushes the context's filter into the store as a pre-filter and over-fetches until
K rows survive; only that authorized pool reaches the reranker. `graph_search`
authorizes its summary at the `GraphSummary` boundary with a guard that has no
ownership index (a summary is not a registry row; its tenant comes from the
provenance of its entities).

The corpus is published for two tenants: `contoso-demo` owns all of it, and
`fabrikam` owns its own `hr-vacation` document with the **same id**. The demo
subject's `get_chunk("hr-vacation#0")` always returns the `contoso-demo` row.

The graph behind `graph_search` is built from the `contoso-demo` tenant's `Public`
rows only. A `fabrikam` caller (over HTTP) therefore gets no graph summaries at all,
not a filtered view of its own documents: the sample graph holds no other tenant's
content.

The HTTP host (`samples/McpHttpServer`) builds the scope from the bearer
token instead (`ClaimsRetrievalScopeFactory`) and reads the durable registry.

> **stdio gotcha:** stdout is the JSON-RPC wire. All logging goes to **stderr**
> (`LogToStandardErrorThreshold = LogLevel.Trace`). A stray `Console.WriteLine`
> on stdout corrupts the protocol.

## Run it

```bash
dotnet run --project samples/McpServer
```

The server blocks on stdin — that is expected for a stdio server. A host
(Claude Desktop / VS Code / the MCP Inspector) launches it as a child process.

## Claude Desktop config

Add to `claude_desktop_config.json` (Settings → Developer → Edit Config):

```json
{
  "mcpServers": {
    "smartdocs": {
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "C:\\Users\\Dahir\\Documents\\Mastering RAG\\RAG-in-DotNet\\samples\\McpServer"
      ]
    }
  }
}
```

## VS Code config

Add to `.vscode/mcp.json` in your workspace:

```json
{
  "servers": {
    "smartdocs": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["run", "--project", "samples/McpServer"]
    }
  }
}
```

## Consuming it from code

`Client.cs` shows the Microsoft Agent Framework (MAF) client path —
`McpClient.CreateAsync(transport)` → `ListToolsAsync()` → `chatClient.AsAIAgent(...)`
→ `agent.RunAsync(...)`. It is compiled but not run by `Program` (it needs a live
chat client). **Footgun:** an `HttpTransportMode.Sse` client against a
Streamable-HTTP server gets an empty tool list and the agent then hallucinates
tool calls — match the client transport mode to the server.
