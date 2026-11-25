# Agent Framework surfaces SmartDocs does not wire

Companion to Chapter 22, *Bounded Agents, Workflows, and Memory*. The chapter
builds every bound by hand on `ChatClientAgent` so each one stays visible. This
page keeps the notes on Microsoft Agent Framework surfaces the companion code
does **not** use, so a reader who wants them knows where they plug in. Nothing
below is exercised by the repository's tests or samples.

## The Harness: a batteries-included agent loop

`Microsoft.Agents.AI.Harness` is stable (first non-preview NuGet version 1.14.0,
per ADR-0018's correction of ADR-0016). Its `AsHarnessAgent()` extension on
`IChatClient` returns a `HarnessAgent` pre-wired with much of what Chapter 22
assembles by hand: compaction, tool approval (Chapter 26), file memory and
access, a todo provider, skills, OpenTelemetry, and background agents, each
behind a `Disable…` switch on `HarnessAgentOptions` (some of those options are
experimental). Your grounding plugs in through the same `AIContextProviders`. It
is built for coding-style agents, so disable file access and web search for
retrieval and switch on only what you can justify.

```csharp
// Illustrative: the Harness entry point; SmartDocs keeps its explicit ChatClientAgent.
using Microsoft.Agents.AI;      // HarnessAgent, HarnessAgentOptions
using Microsoft.Extensions.AI; // AsHarnessAgent lives in this namespace

HarnessAgent agent = chatClient.AsHarnessAgent(new HarnessAgentOptions
{
    Name = "smartdocs-harness",
    HarnessInstructions = "Answer from the retrieved passages; cite [Source n].",
    AIContextProviders = [memoryProvider],   // the same SmartDocsMemoryProvider
    DisableFileMemory = true, DisableWebSearch = true, DisableTodoProvider = true,
});
```

## Session stores for a hosted service

Workflow checkpoints cover the workflow; the agent's session still needs an
`AgentSessionStore`. MAF's preview Hosting packages add
`AzureBlobAgentSessionStore` (`Microsoft.Agents.AI.Hosting.AzureStorage`). The
companion code does not pin them, so check the current preview on NuGet, and
whatever store you choose, partition its keys by tenant and subject as
`SmartDocsSessionKeys.For` does.

## Workflow checkpointing

MAF workflows checkpoint at superstep boundaries, so a run can pause and resume.
The companion code does not checkpoint its workflows. If you add it, make your
own side effects idempotent, because a resumed run may replay the superstep that
produced them.

## Declarative agents and workflows in YAML

MAF can load instructions, tools, memory configuration, and workflow topology from
version-controlled YAML (`Microsoft.Agents.AI.Workflows.Declarative`), so a
platform team can change a worker without a recompile. Treat that YAML as code
with security impact: a workflow that makes HTTP calls should allow only the
hosts it needs.

## Workflow telemetry span names

The sample observed span names such as `invoke_agent researcher` and
`execute_tool vector_search`. GenAI span names have changed between releases: the
workflow run span, for one, is now `invoke_workflow <name>`, tagged
`gen_ai.workflow.name` (the MAF 1.28 rename recorded in
`docs/qualification/maf-1.28.md`). SmartDocs never emits it, because its
workflows are not built with `WorkflowBuilder.WithOpenTelemetry()`.

## Notes moved from the chapter (2026-11-25)

- **Mem0Provider.** The first edition wired a `Mem0Provider` for long-term
  memory. Its package has not followed the framework's 1.x releases, so the
  companion code no longer references it. Any memory backend that implements
  `AIContextProvider` plugs into `SmartDocsAgent.CreateWithMemory` without a
  change to the agent code.
- **The first-edition memory bug.** The first edition's provider overrode
  `InvokingCoreAsync` and returned only its memory message; because the agent
  replaces its request with whatever that hook returns, the question, history,
  tools and instructions were silently dropped. The second edition overrides
  `ProvideAIContextAsync` and `StoreAIContextAsync`, and a unit test pins that
  the provider returns only its own contribution.
- **Run options.** `RetrievalContextRunOptions.With` stores the caller's
  context in `AgentRunOptions.AdditionalProperties`, which trusted host code sets
  and the model never sees.
- **Package status, read from nuget.org on 2026-11-25.** `Microsoft.Agents.AI.Harness`
  1.28.0 is stable (first stable version 1.14.0). `Microsoft.Agents.AI.Hyperlight`,
  `Microsoft.Agents.AI.LocalCodeAct`, `Microsoft.Agents.AI.A2A` and
  `Microsoft.Agents.AI.DevUI` ship only `-preview` versions (latest
  1.28.0-preview.261106.1).
