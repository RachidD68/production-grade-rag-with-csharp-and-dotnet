# SmartDocs.Mcp

Model Context Protocol (MCP) server surface for the **SmartDocs** RAG stack — the
companion library to *Production-Grade RAG with C# and .NET*.

Exposes the SmartDocs retrieval pipeline to MCP clients (IDEs, agents) through tools
(`search`, `get_chunk`, `ingest`, `graph_search`) and chunk resources, built on the
official `ModelContextProtocol` SDK. The surface is kept trim/AOT-clean so it can be
published ahead-of-time as a self-contained MCP server.

## The boundary

Every tool call and resource read runs in its own `RetrievalContext` scope:
`WithSmartDocsRetrievalScope()` begins it from the host's `IRetrievalScopeFactory`
(the bearer principal over HTTP, a demo subject on stdio). The tools read that ambient
context, refuse a call without one, and pass their output through the host's
`IDisclosureGuard` at the `McpTool` boundary (`graph_search`: `GraphSummary`).
`get_chunk` and the `smartdocs://chunk/{id}` resource resolve the key
`(tenant, chunk id, published version)`, so an id is never ambiguous across tenants,
and `ingest` stamps the caller's tenant, never one from the arguments.

## Install

```bash
dotnet add package SmartDocs.Mcp
```

## License

MIT © Rachid Dahir
