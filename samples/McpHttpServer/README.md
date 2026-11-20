# Ch18 — SmartDocs MCP Server (Streamable HTTP, prod)

The production sibling of [`McpServer`](../McpServer/README.md): the
same SmartDocs pipeline and the same tools, exposed over the **Streamable HTTP**
transport at a single `/mcp` endpoint, behind **JWT bearer** authentication.

## What differs from the stdio host

- **Authentication** — JWT bearer, the OAuth 2.0 Resource-Server model. The MCP
  endpoint requires an authenticated principal:
  `app.MapMcp().RequireAuthorization()`. `MapMcp()` is the line the chapter's
  listing omits.
- **Retrieval context** — every tool call and resource read begins its own
  `RetrievalContext` scope (`WithSmartDocsRetrievalScope()`) from
  `ClaimsRetrievalScopeFactory`: the tenant (`tid`) and the subject
  (`NameIdentifier`, else `sub`) come from the token, the entitlements from the
  composition's `IEntitlementSource`, and the active generation is pinned once per
  call. A token without a tenant or subject gets an error result
  (`Access denied: ...`) and the tool never runs — there is no anonymous fallback.
- **Entitlements** — `ClaimsEntitlementSource` by default (clearance / office /
  silo / groups claims; the revocation SLA is the token lifetime). Set
  `Mcp:EntitlementsFile` to use a revocable `FileEntitlementSource` instead
  (SLA = file reload + the guard's 30 s TTL).
- **Disclosure** — tool output passes `DisclosureGuard`, composed with
  `TenantGuard`, over a `FileDocumentRegistryReader` (the lock-free reader of the
  durable registry): ownership is checked against the registry, and a row whose
  version is not the published one is dropped. `get_chunk` builds the key
  `(tenant, chunk id, published version)`, so `hr-vacation#0` resolves to a
  different row for `contoso-demo` and for `fabrikam`.
- **Transport** — `WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)`.
  Stateless is the spec default since MCP 2026-07-28 (no `initialize` handshake,
  no `Mcp-Session-Id`; clients start with `server/discover`). Switch to
  `Stateful` only for `subscriptions/listen` (resource / list-changed
  notifications) — sampling and elicitation no longer need a session: elicitation
  is now a multi-round-trip request (`input_required`) on the ordinary request
  stream, and sampling is deprecated.

## Run it

```bash
dotnet run --project samples/McpHttpServer
```

Set the authorization server coordinates (appsettings or environment):

```json
{
  "Mcp": {
    "Authority": "https://login.example.com/",
    "Audience": "smartdocs-mcp"
  }
}
```

The corpus and pipeline (`Corpus.cs`, `Stubs.cs`, `SmartDocsComposition.cs`) are
linked from the stdio sample so both hosts run the same offline corpus — only the
transport, the scope factory, the entitlement source and the registry backend
differ. As in the stdio host, `graph_search` runs over a graph built from the
`contoso-demo` tenant's `Public` rows only: a `fabrikam` token gets no graph
summaries, because the sample graph holds no `fabrikam` content.

The sample is its own ingestion writer: at start-up it publishes the offline corpus
into a fresh `FileDocumentRegistry` directory under `Mcp:RegistryRoot` (default:
the temp folder), closes the writer, and serves from the reader. In production the
reindex job is the single writer and this host opens only the reader over the
job's directory.
