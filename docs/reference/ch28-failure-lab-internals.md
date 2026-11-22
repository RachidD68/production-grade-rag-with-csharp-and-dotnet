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
