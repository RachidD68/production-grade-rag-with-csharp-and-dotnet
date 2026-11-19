# FailureLabs.VersionPair: compiles, then fails at run time (Chapter 28)

The fifth failure lab. The four other labs live in `samples/FailureLabs` and run
inside the solution; this one cannot, because one of its two states is a package
pair that builds but does not run. `RAG-in-DotNet.slnx` must always build and run,
so this project is outside it.

**Invariant.** The app that builds also starts and makes one chat-client call.

| State | Pin set | Result |
|---|---|---|
| `Broken` | `Microsoft.Extensions.AI.OpenAI` overridden to an older release (`VersionOverride` in the project file) beside the central `OpenAI` pin | builds; the call throws `TypeLoadException`; exit code 3 |
| `Fixed` | the central pins from `Directory.Packages.props` | builds; the call reaches the network (a closed local port) and fails there; exit code 0 |

```bash
dotnet run --project samples/FailureLabs.VersionPair --property:LabVariant=Broken
dotnet run --project samples/FailureLabs.VersionPair --property:LabVariant=Fixed
```

`LabVariant` defaults to `Fixed`. Each state restores into its own `obj/<state>/`
and `bin/<state>/` folder, so the two pin sets never share a package graph.

## What breaks, and where

The older `Microsoft.Extensions.AI.OpenAI` was compiled against an `OpenAI` release
that had a type named `OpenAI.Responses.GlobalMcpToolCallApprovalPolicy`. The
central `OpenAI` pin no longer has it. The compiler never sees the problem: the
program only calls `AsIChatClient`, whose signature did not change. The runtime
finds it the first time it JIT-compiles the code that maps a `HostedMcpServerTool`
onto a Responses request:

```
System.TypeLoadException: Could not load type 'OpenAI.Responses.GlobalMcpToolCallApprovalPolicy' from assembly 'OpenAI, ...'.
```

The program therefore sends its one call through the **Responses** client with a
hosted MCP tool attached. A plain chat-completions call never reaches that code,
so it runs on both pin sets and would hide the defect. That is the lesson of the
lab: a bad pair can pass every build, and every test that does not take the one
code path that loads the missing type.

The endpoint is `http://127.0.0.1:9`, a closed port. No key, no model and no
network are needed. A connection error means every type loaded.

## The test

`tests/SmartDocs.FailureLabs.Tests/VersionPairLabTests.cs` runs both states with
`dotnet run`. It is gated by `RUN_BUILD_LABS=1`, because each state is a restore and
a build; the CI workflow sets the variable in its own step, so both states are
asserted on every push while a local `dotnet test` stays fast.

```bash
RUN_BUILD_LABS=1 dotnet test tests/SmartDocs.FailureLabs.Tests --filter VersionPairLabTests
```
