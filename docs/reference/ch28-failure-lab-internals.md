# Chapter 28 reference: failure-lab build and evidence details

Companion to *Production Failure Labs* (Chapter 28 of the second edition). The
chapter keeps the incident method, the five labs and the canonical regression
test; this page keeps the build plumbing and the evidence details that moved out
of it.

## The version-pair lab's build isolation

`samples/FailureLabs.VersionPair` is outside the solution because its broken
state restores, builds and passes ordinary tests, then throws at run time. Its
`Directory.Build.props` does two things the project file cannot:

- **Separate outputs per pin set.** `LabVariant` defaults to `Fixed`, and
  `BaseIntermediateOutputPath` / `BaseOutputPath` become `obj\$(LabVariant)\` and
  `bin\$(LabVariant)\`, so running `Broken` and then `Fixed` never reuses the
  other set's `project.assets.json` or binaries. These properties must be set
  before `Microsoft.Common.props`, which is why they live in
  `Directory.Build.props`.
- **Audit warnings silenced for this project only.** The broken set pins an old
  `Microsoft.Extensions.AI.OpenAI` on purpose. A future vulnerability advisory on
  that release would raise NU1901-NU1904 at restore, and warnings-as-errors would
  then fail the build (exit 1) before the lab can show its `TypeLoadException`
  (exit 3). `NoWarn` lists those four codes here and nowhere else.

The exit codes are constants in `samples/FailureLabs.VersionPair/Program.cs`:
`TypesLoaded = 0`, `LoadFailure = 3`.

## How the tests run the version-pair lab

`VersionPairLabTests` (in `tests/SmartDocs.FailureLabs.Tests`) runs both states
as child processes and is gated by `RUN_BUILD_LABS=1`, because each state is a
full restore and build. `.github/workflows/ci.yml` sets the variable in its own
step. The freeze run of 2026-11-20 passed both states with the gate set
([production-readiness.md](../production-readiness.md), level 4).

## Registry durability in the composition report

`FileDocumentRegistry` and `InMemoryDocumentRegistry` expose `Durability`
(`Volatile` or `Durable`). Each named composition declares a
`MinimumRegistryDurability` (`src/SmartDocs.Api/Composition/NamedCompositions.cs`);
for a durable profile the composition report's registry check reads
"Durable, read lock-free from '<directory>'", and a missing registry folder fails
the check before the host starts. Only `OfflineDemo` accepts a volatile
registry, and it is its own (only) writer.

## Full lab output (moved from the chapter, 2026-11-25)

The chapter quotes only the diagnostic lines. These are the complete evidence
blocks as the chapter printed them through the 2026-11-22 build; re-run
`dotnet run --project samples/FailureLabs -- all --variant broken` (and
`--variant fixed`) to regenerate them on your machine. The lab clock and the
offline embeddings make them deterministic.

### filtered-ann-recall

```
== filtered-ann-recall (broken) ==
  rows: 500
  tenantRows: 10
  tenantShare: 2 %
  ef: 50
  candidatesFromTenant: 0
  returned: 0
  recall@5: 0.00
  exactRecall@5: 1.00
  otherTenantRowsReturned: 0
result: BROKEN

== filtered-ann-recall (fixed) ==
  ...
  candidatesFromTenant: pre-filtered
  returned: 5
  recall@5: 1.00
  exactRecall@5: 1.00
  otherTenantRowsReturned: 0
result: HOLDS
```

### stale-generation

```
== stale-generation (broken) ==
  g1: g-20261119-001
  g2: g-20261119-002
  request1.generation: g-20261119-001
  request1.answer: Employees accrue twenty vacation days per year [Source 1].
  pointerAfterPublish: g-20261119-002
  g1StateAfterPublish: Retired
  request2.cacheHit: True
  request2.generation: g-20261119-001
  request2.answer: Employees accrue twenty vacation days per year [Source 1].
  request3.cacheHit: False
  request3.generation: g-20261119-001
  request3.answer: Employees accrue twenty vacation days per year [Source 1].
result: BROKEN

== stale-generation (fixed) ==
  ...
  request2.cacheHit: False
  request2.generation: g-20261119-002
  request2.answer: Employees accrue twenty-five vacation days per year [Source 1].
  request3.cacheHit: False
  request3.generation: g-20261119-002
  request3.answer: Employees accrue twenty-five vacation days per year [Source 1].
result: HOLDS
```

### cross-tenant-cache

```
== cross-tenant-cache (broken) ==
  question: What does the travel policy say about flights?
  contoso.answerTenant: contoso
  contoso.cacheHit: False
  partitionShared: True
  fabrikam.cacheHit: True
  fabrikam.answerTenant: contoso
  fabrikam.repeatCacheHit: True
  fabrikam.repeatAnswerTenant: contoso
result: BROKEN

== cross-tenant-cache (fixed) ==
  ...
  partitionShared: False
  fabrikam.cacheHit: False
  fabrikam.answerTenant: fabrikam
  fabrikam.repeatCacheHit: True
  fabrikam.repeatAnswerTenant: fabrikam
result: HOLDS
```

### orphans-after-restart

```
== orphans-after-restart (broken) ==
  registryDurability: Volatile
  rowsBeforeRestart: 3
  priorVersionKnownAfterRestart: False
  deletedRows: 0
  rowsAfterDelete: 3
result: BROKEN

== orphans-after-restart (fixed) ==
  registryDurability: Durable
  rowsBeforeRestart: 3
  priorVersionKnownAfterRestart: True
  deletedRows: 3
  rowsAfterDelete: 0
result: HOLDS
```

## Lab contract details

- `LabVariantSelector.VariablePrefix` is `SMARTDOCS_LAB_`; `FromEnvironment`
  trims the variable and compares it with `broken` case-insensitively, otherwise
  `Fixed`. Without `--variant`, the runner lets each lab read its own variable.
- Evidence values are formatted with the invariant culture.
- `AuthorizedVectorStore.SearchAsync` also throws
  `RetrievalContextRequiredException(DisclosureBoundary.VectorSearch)` with no
  context and rejects a non-positive `topK`.
- `RetrievalContextCacheScope.Permits` returns `false` without a current
  `RetrievalContext`; its hit check uses the same context's `Permits`.
- The price of a durable registry: `FileDocumentRegistry` takes an exclusive
  writer lock and refuses a second writer rather than merging, so in the
  deployed shape the reindex job is the only writer and the hosts only read.
- The single retry layer is set in
  `src/SmartDocs.Core/DependencyInjection/ServiceCollectionExtensions.cs`: when a
  resilient transport is present, the client gets
  `new HttpClientPipelineTransport(transport)` and
  `new ClientRetryPolicy(maxRetries: 0)`.
