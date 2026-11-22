# Appendix G reference: framework and SDK notes off the SmartDocs path

Moved out of Appendix G (Debugging Checklist) of the second edition. The
appendix keeps the symptoms a SmartDocs reader meets; this page keeps the
member-level details and the release-note items that do not touch a SmartDocs
code path. The companion code pins Microsoft Agent Framework 1.28.0 (ADR-0019).

## Renamed surfaces in the MAF 1.x line

Symptom: a member from the docs or an older sample does not exist on the
installed MAF version. Verify a member against the installed assembly before
trusting an older snippet. The renames a SmartDocs reader meets:

- Streaming a workflow is `InProcessExecution.RunStreamingAsync` (not `StreamAsync`).
- An agent joins a workflow through `agent.BindAsExecutor`.
- An `AIContextProvider` hooks the loop with `InvokingCoreAsync` and `InvokedCoreAsync`.
- An MCP client is `McpClient.CreateAsync`; there is no `McpClientFactory`.
- An MCP resource template uses `UriTemplate` (not `Uri`).
- `MapMcp()` defaults to the app root, so pin it to `"/mcp"`.
- `AsAIAgent` on `ChatClientExtensions` adapts an `IChatClient` to an agent.

## The DevUI is unreachable from another machine

This is not a CORS problem. The DevUI binds to loopback and checks the Host
header, so a remote request is refused before any CORS policy runs. It ships as
its own preview package, which the companion code does not reference. The DevUI
preview that matches the pinned framework (1.28.0-preview.261106.1, November 6,
2026) documents remote access through `DevUIOptions.AllowRemoteAccess` with an
`AuthToken`; on an older preview, confirm those options exist. Keep the DevUI out
of production hosts.

## Conversations of a Foundry-hosted agent are gone after an upgrade

The hosting registration changed. MAF 1.28.0 lists it as a breaking change:
Foundry-hosted apps now register with `builder.AddFoundryResponses(...)`, and no
migration is provided for hosted Responses state written before. Drain or export
conversations before upgrading. This is not on a SmartDocs path.

## A declarative workflow's HTTP step fails after a redirect

The other breaking change in MAF 1.28.0: the declarative-workflow
`DefaultHttpRequestHandler` rejects an `HttpClient` returned for a redirect.
Follow the redirect in your own handler, or point the step at the final URL. This
is not on a SmartDocs path either.

## Prompt Shields and the Azure.AI.ContentSafety package

Azure AI Prompt Shields is GA, but the GA `Azure.AI.ContentSafety` 1.0.0 package
(December 2023) does not expose it. The `1.1.0-beta.1` prerelease (September 18,
2026) adds `ContentSafetyClient.ShieldPrompt` and `ShieldPromptAsync`; weigh the
beta before production. (The comment in `Directory.Packages.props` and the remarks
on `PromptShieldDetector` predate that prerelease.)

The companion `PromptShieldDetector`
(`src/SmartDocs.Security/ContentSafety/PromptShieldDetector.cs`) calls the REST
endpoint instead:

```
POST {endpoint}/contentsafety/text:shieldPrompt?api-version=2024-09-01
{ "userPrompt": "...", "documents": ["...", "..."] }
```

It branches on `userPromptAnalysis.attackDetected` and
`documentsAnalysis[].attackDetected`. Authenticate with a managed-identity bearer
token, not a key. The detector is unit-tested offline against a stub handler; it
is not exercised against the live service in CI.
