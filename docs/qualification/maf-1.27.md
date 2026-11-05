# Qualification record — MAF 1.27.0

This file records how the MAF 1.27.0 upgrade was qualified. The decision and the
package table are in [ADR-0018](../decisions/0018-maf-1.27.md).

## Step 1 — the MAF floors (offline)

The first pass moved only the packages whose minimum versions MAF 1.27.0
declares in its NuGet metadata, and changed no C# code:

- Microsoft.Agents.AI, .Abstractions, .OpenAI, .Workflows → 1.27.0
- Microsoft.Extensions.AI 10.10.0; .Abstractions and .OpenAI 10.10.1
- Microsoft.Extensions.AI.Evaluation, .Quality, .Reporting 10.10.0
  (Safety and NLP 10.10.0-preview.1.26459.2)
- Microsoft.Extensions.VectorData.Abstractions 10.10.0
- OpenAI 2.14.0
- Microsoft.Extensions.* and ASP.NET Core 10.0.12

Restore then failed with two `NU1109` downgrade errors, which identified two
transitive floors that are easy to miss:

- `OpenTelemetry.Api` ≥ 1.18.0, required by Microsoft.Agents.AI.Workflows
  (a floor raised in MAF 1.21.0);
- `Microsoft.OpenApi` ≥ 2.12.0, required by Microsoft.AspNetCore.OpenApi 10.0.12.

With those two raised, all 52 projects built in Release with
`TreatWarningsAsErrors`, 458 tests passed with 1 skipped (the ONNX real-model
test), and 14 samples plus `eval-runner --gate` ran offline and exited 0.

Limits of that pass: NuGet auditing was off, no live service was called (the
gated integration tests returned early and were counted as passes), and 36 of
the 76 central pins — including ModelContextProtocol, Qdrant.Client and
Neo4j.Driver — were left where they were.

## Step 2 — the current cohort (this repository, 2026-11-05)

ADR-0018 moves the whole cohort to the current releases, removes
Azure.AI.OpenAI and Mem0, and fixes the two defects the upgrade exposed
(the unused resilient transport and the memory provider's unmerged context).
Its *Verification* section lists the checks: audited restore, warnings-as-errors
build, format check, the full test run with live-service tests reported as
skipped, live Ollama and Qdrant runs, the offline sample sweep and the AOT
analysis of the MCP server.

## Re-qualifying a later MAF release

1. Read every release note between the current pin and the target, and list
   the items marked breaking.
2. Read the target's `.nuspec` for each MAF package you reference and raise
   the floors it declares, then run `dotnet restore` and resolve any `NU1109`.
3. Move the adapters together: never raise `OpenAI` without the matching
   `Microsoft.Extensions.AI.OpenAI`.
4. Restore with `-p:NuGetAudit=true -p:NuGetAuditMode=all`; build with
   `-warnaserror`; run `dotnet format --verify-no-changes`.
5. Run `dotnet test` and check the *skipped* count, then rerun with the
   `RUN_*_INTEGRATION=1` gates against local services.
6. Run the samples and `tools/eval-runner --gate`, and record the results in a
   new ADR.
