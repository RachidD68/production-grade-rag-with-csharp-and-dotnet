# Chapter 2 reference: how the dependency cohort got here

*Moved out of the book on 2026-11-25. Sources: [ADR-0018](../decisions/0018-maf-1.27.md)
and [ADR-0019](../decisions/0019-maf-1.28-mcp-2.4.md); if this page and an ADR
disagree, the ADR wins.*

Chapter 2 (*The .NET Toolkit and Reproducible Environments*) lists four facts
about the cohort that touch a RAG pipeline. This page keeps the version history
behind them: which MAF release brought each change, and what the move off the
first edition's 1.20.0 line ran into.

## Which release changed what

The repository moved the cohort in November 2026, from the first edition's
MAF 1.20.0 line to 1.27.0 (ADR-0018), then froze on 1.28.0 for the second
edition (ADR-0019). Eight MAF releases shipped in between. The four changes the
chapter keeps:

| Change | Release | Notes |
|---|---|---|
| `Azure.AI.OpenAI` removed | 1.21.0 | Azure OpenAI is reached with the plain OpenAI SDK on the resource's `/openai/v1/` endpoint, with an API key or an Entra ID token (scope `https://ai.azure.com/.default`). |
| OpenAI SDK and adapter move as a pair | 1.23.0 | Requires OpenAI 2.14 beside Microsoft.Extensions.AI.OpenAI 10.10.1 or later. The older pair compiles and then throws `TypeLoadException` (see `samples/FailureLabs.VersionPair`). |
| Strict tool approvals | 1.22.0, 1.25.0, 1.26.0 | An approval is bound to the request it answers (1.22.0); unanswered requests are rejected on the next run (1.25.0); duplicate request ids are rejected (1.26.0). |
| A real session store | 1.22.0, 1.26.0 | `AgentSessionStore` with partitioned keys (1.22.0) and `DeleteSessionAsync` (1.26.0). |

ADR-0018 lists every release from 1.21.0 to 1.27.0 with its date.

## NU1109 on the first move

With `CentralPackageTransitivePinningEnabled` on, a package whose floor sits
above a central pin stops restore with `NU1109` (package downgrade). When the
repository first moved off the 1.20.0 line, restore failed with exactly two:

- `Microsoft.Agents.AI.Workflows` needed a newer `OpenTelemetry.Api`.
- The ASP.NET Core OpenAPI package needed a newer `Microsoft.OpenApi`.

Raising those two pins was the whole fix; ADR-0018 has the versions. Turning
transitive pinning off would also have silenced the error, and would have let a
vulnerable transitive version back in.

## Dead pins found with `dotnet nuget why`

At the 1.28.0 freeze, `dotnet nuget why` reported no dependency at all for
three central pins: `Microsoft.Agents.AI.OpenAI`,
`Microsoft.Extensions.AI.Evaluation.Reporting` and `Microsoft.Bcl.Memory`. They
were removed on 2026-11-21 (ADR-0019, follow-up); no restored graph changed.

## The LangVersion pin, measured

On a scratch `net10.0` project with no `LangVersion`, SDK 11.0.100 reported a
default of 14.0, and 15.0 only after the project was retargeted to `net11.0`.
So the `LangVersion` 14 pin in `Directory.Build.props` changes nothing in
today's build; it keeps C# 14 when someone retargets a project or sets the
language to `latest` or `preview`.

## The `Microsoft.OpenApi` pin

`Directory.Packages.props` pins `Microsoft.OpenApi` although no project
references it by name. It arrives through `Microsoft.AspNetCore.OpenApi`, which
requires `[2.13.0, 3.0.0)`, and the pin keeps it on a version clear of
GHSA-v5pm-xwqc-g5wc (fixed in 2.7.5 on the 2.x line; the advisory also covers
3.x up to 3.5.3, fixed in 3.5.4). Microsoft.OpenApi 3.x is the line ASP.NET
Core 11 uses.
