# Qualification record — MAF 1.28.0 and MCP C# SDK 2.4.0 (rehearsal)

This file records the rehearsal of the 1.27.0 → 1.28.0 bump (decision D-A). The
decision and its status are in [ADR-0019](../decisions/0019-maf-1.28-mcp-2.4.md).
Branch `rehearsal/maf-1.28`, created from `edition-2` at `b745339`, run on
2026-11-19.

## Environment

- Windows 11 Pro, .NET SDK 11.0.100 (`global.json` `rollForward: latestMajor`,
  `LangVersion` 14), ASP.NET Core runtime 10.0.15, target `net10.0`.
- Local Ollama 0.40.16 with `llama3.2` for the one live sample.

## Step 1 — what NuGet has

Checked on the flat container (`api.nuget.org/v3-flatcontainer/<id>/index.json`):

| Package | Latest | Notes |
|---|---|---|
| Microsoft.Agents.AI, .Abstractions, .OpenAI, .Workflows | 1.28.0 | stable; no preview line for these ids |
| ModelContextProtocol, .Core, .AspNetCore | 2.4.0 | stable |
| Microsoft.Extensions.AI.Abstractions | 11.0.0 | not adopted (D-B) |

## Step 2 — declared dependency ranges (`.nuspec`, `net10.0` group)

All ranges are minimums (`>=`) unless shown in brackets.

| Package 1.28.0 / 2.4.0 | Declares |
|---|---|
| Microsoft.Agents.AI.Abstractions | Microsoft.Extensions.AI.Abstractions 10.11.0 |
| Microsoft.Agents.AI | Agents.AI.Abstractions 1.28.0; Extensions.AI 10.11.0; Extensions.AI.Abstractions 10.11.0; Extensions.AI.Evaluation 10.11.0; Extensions.Compliance.Abstractions 10.10.0; DependencyInjection.Abstractions 10.0.13; FileSystemGlobbing 10.0.12; Logging.Abstractions 10.0.13; VectorData.Abstractions 10.10.0; ML.Tokenizers 2.0.0 |
| Microsoft.Agents.AI.OpenAI | the above + Extensions.AI.OpenAI 10.11.0; OpenAI 2.14.0 |
| Microsoft.Agents.AI.Workflows | the Microsoft.Agents.AI set + OpenTelemetry.Api 1.18.0 |
| ModelContextProtocol.Core | Extensions.AI.Abstractions 10.11.0; Logging.Abstractions 10.0.14 |
| ModelContextProtocol | ModelContextProtocol.Core [2.4.0]; Caching.Abstractions 10.0.14; Hosting.Abstractions 10.0.14 |
| ModelContextProtocol.AspNetCore | ModelContextProtocol [2.4.0] |

For comparison, `Microsoft.Agents.AI` 1.27.0 declared Extensions.AI 10.10.0,
.Abstractions 10.10.1, .Evaluation 10.10.0 and the 10.0.12 Extensions; MCP
`.Core` 2.3.1 declared Logging.Abstractions 10.0.13. Every 1.28 / 2.4 floor is
at or below the ADR-0018 pins, so MEAI and VectorData stay on 10.11.0 and
OpenAI on 2.14.0.

## Step 3 — the bump

Only seven `PackageVersion` lines in `Directory.Packages.props` changed
(the four MAF ids to 1.28.0, the three MCP ids to 2.4.0), plus comments.

| Check | Command | Result |
|---|---|---|
| Audited restore | `dotnet restore RAG-in-DotNet.slnx --force -p:NuGetAudit=true -p:NuGetAuditMode=all` | exit 0, no `NU19xx` advisory, no `NU1109` |
| Build | `dotnet build RAG-in-DotNet.slnx -c Release -warnaserror` | 0 warnings, 0 errors |
| Format | `dotnet format RAG-in-DotNet.slnx --verify-no-changes --severity warn` | exit 0 |
| Tests | `dotnet test RAG-in-DotNet.slnx -c Release --no-build` | 703 passed, 5 skipped, 0 failed |

Resolved versions in `project.assets.json`: Microsoft.Agents.AI(.Abstractions,
.Workflows) 1.28.0, ModelContextProtocol(.Core, .AspNetCore) 2.4.0,
Microsoft.Extensions.AI(.Abstractions, .OpenAI, .Evaluation, .Quality) 10.11.0,
Evaluation.Safety / .NLP 10.11.0-preview.1.26513.7, VectorData.Abstractions
10.11.0, OpenAI 2.14.0, OpenTelemetry.Api 1.20.1.
`Microsoft.Agents.AI.OpenAI` does not resolve anywhere: it is pinned but no
project references it.

Tests by assembly:

| Assembly | Passed | Skipped | Failed |
|---|---|---|---|
| SmartDocs.UnitTests | 552 | 1 (ONNX real model) | 0 |
| SmartDocs.SecurityTests | 71 | 0 | 0 |
| SmartDocs.EvalTests | 45 | 0 | 0 |
| SmartDocs.IntegrationTests | 35 | 4 (`RUN_*_INTEGRATION` gates: Qdrant, Azure AI Search, two Ollama) | 0 |

The test sources are those of `edition-2` (only comments changed), so the
counts are the `edition-2` counts. The three `McpServerSmokeTests`
(`server/discover` + `tools/list`, `search`, `search_and_rerank`) pass on
MCP 2.4.0.

No break was found, so no failing test was written and no code was changed.

## Step 4 — samples and tools

| Run | Result |
|---|---|
| `Ch14_AzureAiSearchAgent` | exit 0 (offline) |
| `Ch15_ChatMessageInjector` | exit 0 (offline) |
| `Ch19_MultiAgentOrchestration` (Workflows) | exit 0 (offline) |
| `Ch20_GroundTruthEval` | exit 0, "10/10 passed" |
| `Ch23_HumanInTheLoopApproval` | exit 0 |
| `Ch02_SkToMafMigration` | live Ollama: first run hit the 100 s HttpClient timeout while `llama3.2` was loading cold; after warming the model it exits 0 |
| `tools/eval-runner --gate` | exit 0, "GATE: PASS" |
| `Ch21_AotMcpServer` NativeAOT publish (`win-x64`) | no trimming/AOT warning; native link needs the VS C++ workload (not installed) |

## Step 5 — release notes and breaking changes

**MAF 1.28.0.** `github.com/microsoft/agent-framework` (release page, REST API
and `gh`) returned 404 on 2026-11-19, so the notes were not read. Instead:

- Public-API diff (exported types and members, via `MetadataLoadContext`) of
  the four assemblies, 1.27.0 against 1.28.0: **no change**.
- `[Obsolete]` / `[Experimental]` diff: one addition,
  `WorkflowTelemetryOptions.EnableSensitiveData` is obsolete ("Workflow payload
  attributes are no longer emitted. This option has no effect and will be
  removed in version 1.30.0.").
- String-literal diff of `Microsoft.Agents.AI.Workflows.dll`:

| 1.27.0 | 1.28.0 |
|---|---|
| span `workflow_invoke` | span `invoke_workflow` |
| attribute `workflow.name` | attribute `gen_ai.workflow.name` |
| — | attributes `gen_ai.operation.name`, `gen_ai.conversation.id` |
| attributes `executor.input`, `executor.output`, `message.content` | removed |

  Unchanged: `executor.process`, `edge_group.process`, `message.send`,
  `workflow.build`, `workflow.id`, `workflow.definition`, `session.id`,
  `executor.id`, `executor.type`, `message.source_id`, `message.target_id`,
  `message.type`. `Microsoft.Agents.AI.dll` shows no telemetry string change.

Repository grep for `workflow_invoke`, `invoke_workflow`, `workflow.name`,
`executor.input`, `executor.output`, `message.content`, `EnableSensitiveData`,
`WorkflowTelemetryOptions`: no hit in `src/`, `tests/`, `samples/`, `tools/`,
`deploy/` or `docs/` (before this record). The book's chapter sources do not
print these names either.

**MCP C# SDK 2.4.0** (GitHub release, 2026-11-07): experimental MCP Skills
package; legacy OAuth metadata fallback now needs the AppContext switch
`ModelContextProtocol.Authentication.AllowLegacyOAuthMetadataFallback`; OAuth
refresh keeps the refresh token and canonical resource id; `AutoDetect` falls
back to SSE on a 405 with a JSON-RPC error body; `server/discover` probes no
longer commit the protocol version; cancellation and `subscriptions/listen`
fixes; MCP Apps property names matched case-sensitively. API diff of `.Core`:
`McpServerRequestHandler.Handler` (experimental, `MCPEXP002`) changed type from
`Func<…>` to `McpRequestHandler<,>`; `McpJsonUtilities.ProtocolOptions` and
`CacheScopeConverter` added. None of these is used by SmartDocs.

**GHSA-x863-g495-4cjc** ("Missing user ID claims collapse authenticated
principals and allow MCP session hijacking", high): affected
`ModelContextProtocol.AspNetCore` `>= 2.0.0-preview.1, < 2.3.1`, fixed in 2.3.1
(already the `edition-2` pin), still fixed in 2.4.0.
