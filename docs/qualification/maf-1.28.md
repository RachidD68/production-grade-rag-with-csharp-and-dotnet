# Qualification record — MAF 1.28.0 and MCP C# SDK 2.4.0

This file records the 1.27.0 → 1.28.0 bump (decision D-A) and its adoption at
the D7 version freeze. The decision is
[ADR-0019](../decisions/0019-maf-1.28-mcp-2.4.md) (Accepted 2026-11-20).

- **Freeze run (2026-11-20):** branch `freeze/maf-1.28`, created from
  `edition-2` at `f99842a`, with the rehearsal commit cherry-picked and the
  November servicing patches taken. Results in the first section below.
- **Rehearsal (2026-11-19):** branch `rehearsal/maf-1.28`, created from
  `edition-2` at `b745339`. Kept unchanged below as the record of that run; it
  uses the chapter-prefixed sample folder names of that base
  (`Ch20_GroundTruthEval` is now `GroundTruthEval`, and so on).

## Freeze run — 2026-11-20

### Environment

- Windows 11 Pro, .NET SDK 11.0.100 (`global.json` `rollForward: latestMajor`,
  `LangVersion` 14), .NET and ASP.NET Core runtimes 10.0.15, target `net10.0`.
- No local service: Ollama pointed at a closed port
  (`OLLAMA_ENDPOINT=http://127.0.0.1:9`), no cloud settings, `RUN_*_INTEGRATION`
  gates unset.

### What NuGet has (flat container, 2026-11-20)

| Package | Latest | Taken |
|---|---|---|
| Microsoft.Agents.AI, .Abstractions, .OpenAI, .Workflows | 1.28.0 | 1.28.0 |
| ModelContextProtocol, .Core, .AspNetCore | 2.4.0 | 2.4.0 |
| Microsoft.Extensions.AI family (stable ids) | 11.0.0 (10.11.1 on the 10.11 line) | 10.11.1 (D-B) |
| Microsoft.Extensions.AI.Evaluation.Safety, .NLP | 11.0.0-preview.1.26560.3 (10.11.1-preview.1.26569.2 on the 10.11 line) | 10.11.1-preview.1.26569.2 |
| Microsoft.Extensions.VectorData.Abstractions | 11.0.0 (10.11.1 on the 10.11 line) | 10.11.1 |
| Microsoft.Extensions.Http.Resilience, .Resilience | 11.0.0 (10.11.1 on the 10.11 line) | 10.11.1 |
| The 21 ids pinned at 10.0.14 (Microsoft.Extensions.*, Microsoft.AspNetCore.*, Microsoft.Bcl.Memory) | 11.0.0 (10.0.15 on the 10.0 line) | 10.0.15 — every id has it |
| OpenAI | 2.15.0 | 2.14.0 (MEAI.OpenAI 10.11.1 is built against it; 2.15 not qualified) |

The patched `.nuspec` dependency groups are summarised in ADR-0019
(*Servicing patches at the freeze*); every floor they declare is met by the
cohort, so no other pin moved.

### Resolved versions (`project.assets.json`, all projects)

MAF (`Microsoft.Agents.AI`, `.Abstractions`, `.Workflows`) 1.28.0;
ModelContextProtocol, `.Core`, `.AspNetCore` 2.4.0; Microsoft.Extensions.AI,
`.Abstractions`, `.OpenAI`, `.Evaluation`, `.Evaluation.Quality` 10.11.1;
`.Evaluation.Safety` / `.NLP` 10.11.1-preview.1.26569.2;
VectorData.Abstractions 10.11.1; Http.Resilience / Resilience 10.11.1; every
pinned 10.0.x id 10.0.15; OpenAI 2.14.0; OpenTelemetry / `.Api` 1.20.1;
Microsoft.OpenApi 2.13.0. `Microsoft.Agents.AI.OpenAI`,
`Microsoft.Extensions.AI.Evaluation.Reporting` and `Microsoft.Bcl.Memory` are
pinned but resolve in no project. Unpinned transitive packages keep the floor
their parent declares (for example `Microsoft.Extensions.Caching.Abstractions`
resolves to 10.0.13, 10.0.14 or 10.0.15 depending on the project), as on
`edition-2`.

### Gates

| Check | Command | Result |
|---|---|---|
| Audited restore | `dotnet restore RAG-in-DotNet.slnx --force -p:NuGetAudit=true -p:NuGetAuditMode=all` | exit 0, 59 projects restored, 0 vulnerabilities, no warning |
| Build | `dotnet build RAG-in-DotNet.slnx -c Release -warnaserror` | 0 warnings, 0 errors |
| Tests | `dotnet test RAG-in-DotNet.slnx -c Release --no-build` | 1992 passed, 33 skipped, 0 failed (table below) |
| Format | `dotnet format RAG-in-DotNet.slnx --verify-no-changes --severity warn` | exit 0 |
| Eval gate | `dotnet run --project tools/eval-runner -c Release --no-build -- --gate --generator offline` | exit 0, "GATE: PASS — no gate rule blocked." (every delta 0.000) |
| Trim analysis | `dotnet publish samples/AotMcpServer/AotMcpServer.csproj -c Release -r win-x64 -p:PublishTrimmed=true -p:PublishAot=false` | exit 0, 0 warnings, no `ILxxxx` |
| NativeAOT publish | `dotnet publish samples/AotMcpServer/AotMcpServer.csproj -c Release -r win-x64 -p:PublishAot=true` | 0 warnings, no `ILxxxx`; stops at the platform-linker prerequisite check (VS C++ workload not installed), as before |

Tests by assembly:

| Assembly | Passed | Skipped | Failed |
|---|---|---|---|
| SmartDocs.UnitTests (includes the 28 `Category=SampleRun` tests; re-run alone: 28 passed) | 1663 | 1 (ONNX real model) | 0 |
| SmartDocs.IntegrationTests | 137 | 30 (`RUN_*_INTEGRATION` gates) | 0 |
| SmartDocs.SecurityTests | 73 | 0 | 0 |
| SmartDocs.EvalTests | 89 | 0 | 0 |
| SmartDocs.FailureLabs.Tests | 30 | 2 (`VersionPairLabTests`, gated by `RUN_BUILD_LABS`) | 0 |

The counts equal those of `edition-2` at `f99842a`: no test was added or
changed, because no code or test refers to a renamed span or attribute.

Because the freeze moves the MEAI.OpenAI / OpenAI pair, the two gated version-pair
tests were also run on their own (`RUN_BUILD_LABS=1`, `--filter VersionPairLabTests`):
2 passed. The broken pair still fails with `TypeLoadException` on the 10.10.0
override, and the fixed pair loads every type.

### Samples (`dotnet run -c Release --no-build`, stdin closed, 120 s timeout)

Console samples, exit 0: `HelloWorldRag`, `SkToMafMigration`, `MeasuredBaseline`,
`ReliableIngestion`, `ChunkingPlayground`, `ContextualRetrievalDemo`,
`VectorDbComparison`, `IndexingStrategies`, `RetrieverEval`, `RerankingEval`,
`AuthorizationBoundaries`, `AzureAiSearchAgent`, `ChatMessageInjector`,
`VectorlessRetrieval`, `LazyGraphRagDemo`, `McpServer` and `AotMcpServer`
(stdio hosts, exit on closed stdin), `MultiAgentOrchestration`,
`GroundTruthEval` ("LocalEvaluator: 10/10 item-checks passed"),
`MeaiEvaluation`, `SafetyEval`, `DriftAdapterMigration`,
`HumanInTheLoopApproval`, `SecureAzureRag`, `TrustByDesign`, and
`FailureLabs all` (four labs, "result: HOLDS" each).

`EmbeddingBenchmarks` exits 2 by design without Ollama ("Refused: The
benchmark needs Ollama, and it is not reachable"); it is outside the sample
run gate.

Web hosts, started with `--urls http://127.0.0.1:0` in `Production`, logged
"Application started" and were stopped: `McpHttpServer`, `VerticalSliceVariant`.

### Workflow telemetry, observed live

A throwaway console (outside the repository) built a one-executor workflow
with `WorkflowBuilder.WithName("demo").WithOpenTelemetry()` on
`Microsoft.Agents.AI.Workflows` 1.28.0 and listened to every `ActivitySource`.
Source `Microsoft.Agents.AI.Workflows` emitted:

| Span (display name) | Tags |
|---|---|
| `workflow.build` | `workflow.id`, `gen_ai.workflow.name`, `workflow.definition` |
| `invoke_workflow demo` | `gen_ai.operation.name`, `gen_ai.workflow.name`, `workflow.id`, `session.id` |
| `workflow.session` | `workflow.id`, `session.id` |
| `executor.process upper` | `executor.id`, `executor.type`, `message.type` |
| `edge_group.process` | `edge_group.type`, `message.target_id`, `edge_group.delivered`, `edge_group.delivery_status` |

No `workflow_invoke`, no `workflow.name`, no payload attribute. SmartDocs itself
does not call `WithOpenTelemetry` on a workflow and listens only to
`SmartDocs.Agents` (agent spans `invoke_agent <name>`, unchanged) and
`SmartDocs.Pipeline`. Repository grep at the freeze for `workflow_invoke` and
`workflow.name`: no hit outside ADR-0019 and this record.
`SmartDocsAgentTelemetry` sets the agent-level
`OpenTelemetryAgent.EnableSensitiveData`, which 1.28 keeps; only the
workflow-level `WorkflowTelemetryOptions.EnableSensitiveData` is obsolete.

## Rehearsal — 2026-11-19

### Environment

- Windows 11 Pro, .NET SDK 11.0.100 (`global.json` `rollForward: latestMajor`,
  `LangVersion` 14), ASP.NET Core runtime 10.0.15, target `net10.0`.
- Local Ollama 0.40.16 with `llama3.2` for the one live sample.

### Step 1 — what NuGet has

Checked on the flat container (`api.nuget.org/v3-flatcontainer/<id>/index.json`):

| Package | Latest | Notes |
|---|---|---|
| Microsoft.Agents.AI, .Abstractions, .OpenAI, .Workflows | 1.28.0 | stable; no preview line for these ids |
| ModelContextProtocol, .Core, .AspNetCore | 2.4.0 | stable |
| Microsoft.Extensions.AI.Abstractions | 11.0.0 | not adopted (D-B) |

### Step 2 — declared dependency ranges (`.nuspec`, `net10.0` group)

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

### Step 3 — the bump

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

### Step 4 — samples and tools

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

### Step 5 — release notes and breaking changes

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
