# MCP protocol details and release notes behind Chapter 21

Companion to Chapter 21, *MCP Contracts and Secure Boundaries*. The chapter keeps
the decisions (one retrieval context per call, authorize-then-rerank,
tenant-qualified ids, a guarded graph summary). This page keeps the protocol and
release detail that supports them, so the chapter does not have to carry it.
Version facts come from ADR-0016 (the 2026-07-28 protocol revision and the C#
SDK 2.x) and ADR-0019 (MAF 1.28.0, ModelContextProtocol 2.4.0).

## Discovery: fallback and failure modes

- The SDK falls back to the old `initialize` handshake when `server/discover` gets
  no reply within `McpClientOptions.DiscoverProbeTimeout` (5 s by default, which
  the sample client keeps). A rejected protocol version (JSON-RPC error `-32022`)
  is retried down-level. Both usually surface as a slow first call.
- A stdio server that starts slowly can answer the probe too late; the fallback
  `initialize` then reaches a 2026-07-28 server that refuses it. The repo's stdio
  tests (`tests/SmartDocs.IntegrationTests/Mcp/McpStdioServerTests.cs`) set
  `DiscoverProbeTimeout` to infinite and wait on the overall handshake timeout
  instead.
- A capability mismatch is silent: the connection succeeds and the tool list
  comes back empty. When a tool list is empty or a subscription quietly does
  nothing, look at the discover result first.

## Session modes

`HttpServerTransportOptions.SessionMode` takes `HttpServerSessionMode.Stateless`
(the default), `Stateful` (per-client state for servers that push notifications
over a `subscriptions/listen` stream) and `StatefulForInitializeClients`, a
migration aid added in SDK 2.2.0 that keeps a session only for clients still
speaking the old handshake. SmartDocs ships a stateless endpoint at `/mcp`.

## Authorization additions in the 2026-07-28 revision

Mostly on the client and authorization-server side:

- **Client ID Metadata Documents (CIMD).** A client identifies itself with an HTTPS
  URL that serves its metadata, instead of registering dynamically with every
  authorization server.
- **Issuer validation.** The client checks the returned `iss` value against the
  authorization server it started with, which defeats mix-up attacks.
- **SSRF protection.** Whoever fetches client-supplied metadata URLs must refuse
  private and loopback addresses, cap redirects and response sizes, and time out
  quickly.
- **Step-up authorization.** When a call needs more scope than the token carries,
  the server answers 403 with an `insufficient_scope` challenge and the client
  fetches a stronger token. It is the natural shape for an ingest tool.

## The MCP extensions: Tasks, Apps, Skills

The 2026-07-28 revision moved optional features into named extensions, shipped as
separate SDK namespaces.

- **Extensions.Tasks:** a tool returns a task handle and the client polls it
  (`tasks/get`). Use it when a job can outlast a proxy timeout.
- **Extensions.Apps:** ships an interactive UI as a resource. SmartDocs does not
  use it.
- **Extensions.Skills** (SDK 2.4.0, experimental, diagnostic `MCPEXP005`): a
  server publishes agent skills with file digests in a manifest. The digests are
  unsigned and come from the same server, so they prove the files match the
  manifest, not that the server is who it claims to be.

## Agent Framework releases and the MCP client path

Agent Framework releases since the first edition tightened the client side: MCP
sessions scoped per invocation (1.22, breaking), Foundry toolbox connections
pinned to their origin (1.23), approval headers bound to the approved call
(1.24), and invocation headers validated (1.26). The breaking changes in 1.27
touch Foundry hosting and declarative-workflow HTTP redirects, and 1.28 ships the
same public types as 1.27, renaming only workflow telemetry spans. None of them
changes a line of the SmartDocs client (`samples/McpServer/Client.cs`). See
`docs/qualification/maf-1.27.md` and `docs/qualification/maf-1.28.md`.

## Security record

GHSA-x863-g495-4cjc (high, published 2026-11-03) affects
ModelContextProtocol.AspNetCore before 2.3.1 for stateful sessions whose principal
has no NameIdentifier, sub or UPN claim. Fixed in 2.3.1 and kept in 2.4.0 (the
pin); the SmartDocs HTTP host runs stateless, so it is not exposed. Recorded in
ADR-0019 and `docs/qualification/maf-1.28.md`.
