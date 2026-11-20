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

`search` and `search_and_rerank` read the physical index the request was pinned to
(`RetrievalContext.PhysicalIndexName`). Register the authorized reader path
(`AddSmartDocsAuthorizedRetrieval`: `AuthorizedVectorStore` over a
`GenerationRoutingVectorStore`) as the `IVectorStore`; a store bound to another index is
refused with an `InvalidOperationException` instead of being read after a cutover.

### When no scope can be begun

`WithSmartDocsRetrievalScope()` maps exactly one failure to the access-denied result:
`RetrievalContextRequiredException` (no scope factory, an anonymous principal, a principal
without a tenant or subject, an unknown or disabled subject). A tool call then gets an
error result with the text `Access denied: this call has no authenticated retrieval
context.`, and a resource read gets an `McpException` with the same text.

Any other exception from the scope factory (an entitlement source that throws, no active
generation, a cancelled call) is not caught. It leaves the filter, the SDK returns its own
error response, and the tool never runs. The behaviour is still fail-closed; only the
message differs.

## Install

```bash
dotnet add package SmartDocs.Mcp
```

## License

MIT © Rachid Dahir
