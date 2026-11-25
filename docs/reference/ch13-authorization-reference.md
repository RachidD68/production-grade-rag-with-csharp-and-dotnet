# Authorization: denial reasons, entitlement sources, reader-path wiring and boundary tests

Companion reference for the book chapter *Authorization Across the RAG Pipeline*. The chapter
keeps the decision (one `RetrievalContext` per request, one `IDisclosureGuard` at every trust
crossing), the failure modes (a filter that forgot the tenant, a cache shared across callers, a
replayed answer after a revocation) and the measurement (the revocation SLA, observed in
`samples/AuthorizationBoundaries`). This page keeps the member-level detail it points to.

## Denial reasons

`DenialReason` (`src/SmartDocs.Core/Authorization/IDisclosureGuard.cs`). `DenialClassifier`
checks them in this fixed order; the first that applies is the one reported.

| Order | Reason | When |
|---|---|---|
| 1 | `WrongTenant` | The row's tenant stamp names another tenant. Also raises a `tenant-leak-prevented` security incident. |
| 2 | `ClearanceExceeded` | The row's confidentiality level is above the caller's clearance, or is not a recognized level. |
| 3 | `ScopeMismatch` | The caller has an office or silo scope and the row is outside it. |
| 4 | `GroupNotGranted` | The row carries an `AccessGroup` the caller does not hold. |
| 5 | `UnknownOwnership` | The row has no tenant stamp, or the document registry does not record it as owned by the caller's tenant. A missing stamp is never a wildcard. |
| 6 | `UnpublishedVersion` | The row's document version is not the published one (a prepared or superseded version during a re-ingest). |
| 7 | `SubjectDisabled` | The entitlement source returns no entitlements for the subject, or marks it disabled. Every candidate is denied. |

Every denial is counted on `smartdocs.authz.denied` (meter `SmartDocs.Authorization`), tagged
with boundary and reason. Logs carry a count and the request id, never chunk text.

## Entitlement sources and the revocation SLA they give

The guard re-reads entitlements through a cache keyed by tenant and subject, with lifetime
`DisclosureGuardOptions.EntitlementCacheTtl` (30 s by default;
`CompositionChoices.DefaultEntitlementCacheTtl`, configurable with
`SmartDocs:Authorization:EntitlementCacheTtl`). The source adds its own delay.
`NamedCompositions.RevocationSla` prints the resulting SLA in the composition report.

| Source | Used by | Revocation SLA (as the composition report prints it) | Notes |
|---|---|---|---|
| `InMemoryEntitlementSource` (`src/SmartDocs.Core/Authorization/Entitlements.cs`) | Tests, the sample, the offline demo profile | `<= 30 s (entitlement cache TTL)` | `Set` and `Revoke` change it in place. |
| `FileEntitlementSource` (`src/SmartDocs.Security/Authorization/FileEntitlementSource.cs`) | `LocalReference` | `<= 2 s file reload + 30 s entitlement cache TTL` | Reads one `entitlements.json` keyed by tenant, then subject. Reloads on a file-change event or every `DefaultReloadInterval` (2 s). Editing the file is the revocation. A torn write keeps the last good snapshot; a deleted file denies everyone. |
| `ClaimsEntitlementSource` (`src/SmartDocs.Security/Authorization/ClaimsEntitlementSource.cs`) | `AzureReference` | `token lifetime + 30 s entitlement cache TTL (claims entitlement source: no server-side revocation)` | Reads clearance, office, silo and groups from the current principal's token. A removed group keeps working until the token expires, plus the cache TTL, because the guard caches by subject, not by token. A missing clearance claim grants `Public`. |

To make `AzureReference` revocation server-side, replace the claims source with an
`IEntitlementSource` that looks up Entra group membership behind a short cache, or shorten the
token lifetime. This gap is also listed in [production-readiness.md](../production-readiness.md)
and [authorization.md](../authorization.md#known-gaps).

`ClaimsRetrievalScopeFactory` itself takes only two facts from the token, the tenant (`tid`) and
the subject (`NameIdentifier`, falling back to `sub`). The clearance, office, silo and group
claims are read only when the registered entitlement source is `ClaimsEntitlementSource`.

## The reader path: `AddSmartDocsAuthorizedRetrieval`

One registration builds the decorator chain, outermost first:

1. `AuthorizedVectorStore`: pre-filter with `RetrievalContext.ToFilter()`, guard at
   `DisclosureBoundary.VectorSearch`, over-fetch.
2. `ParentResolvingVectorStore`, when parent resolution is on. The guard sits outside it, so it
   checks the parent text actually disclosed, not the child chunk that matched.
3. `GenerationRoutingVectorStore`: resolves the pinned physical index.
4. The physical index of the pinned generation.

```csharp
// from tests/SmartDocs.UnitTests/Routing/AuthorizedRetrievalWiringTests.cs
services.AddSmartDocsAuthorizedRetrieval(new AuthorizedRetrievalOptions
{
    ParentResolution = inner => new ParentResolvingVectorStore(inner),
});
```

Resolving the reader path without a registered guard throws: "Authorized retrieval needs a
registered IDisclosureGuard; register it before resolving the reader path (access is denied by
default)."

`AuthorizedSearchOptions` (`src/SmartDocs.Retrieval/Authorization/AuthorizedVectorStore.cs`):

| Option | Default | Rule |
|---|---|---|
| `OverFetchFactor` | 2 | At least 2. The candidate count is multiplied by it each time the guard leaves fewer than `topK` rows. |
| `MaxCandidates` | 200 | Positive. The loop stops here; if only denied rows exist, the result is short or empty. |

## The MCP `search_and_rerank` tool, first edition versus now

In the first edition the tool reranked first and applied the tenant scope to the reranked result,
so candidates from any tenant reached the hosted reranker. It now pre-filters, runs the guard at
`DisclosureBoundary.McpTool`, over-fetches until enough rows survive, and only then calls the
reranker once (`src/SmartDocs.Mcp/SearchTool.cs`).

## Boundary tests that drive the composed path

| Boundary | Test class |
|---|---|
| Revocation SLA, both sides of the TTL | `tests/SmartDocs.UnitTests/Authorization/RevocationSlaTests.cs` |
| External reranker (with `RecordingExternalReranker`) | `tests/SmartDocs.UnitTests/Authorization/RerankerBoundaryTests.cs` |
| Vector search exit | `tests/SmartDocs.UnitTests/Authorization/VectorSearchBoundaryTests.cs` |
| Caches | `tests/SmartDocs.UnitTests/Performance/CacheBoundaryTests.cs` |
| Citations and replay | `tests/SmartDocs.UnitTests/Generation/CitationBoundaryTests.cs` |
| Agent tools | `tests/SmartDocs.UnitTests/Agents/AgentToolBoundaryTests.cs` |
| Conversation memory | `tests/SmartDocs.UnitTests/Agents/MemoryBoundaryTests.cs` |
| MCP over HTTP | `tests/SmartDocs.IntegrationTests/Mcp/McpHttpBoundaryTests.cs` |

`MutableTimeProvider` (`tests/SmartDocs.UnitTests/Stubs/MutableTimeProvider.cs`) is the
clock the revocation tests advance instead of sleeping.

## The 403 at the API edge

`RetrievalScopeMiddleware` begins the request scope before the endpoint runs and turns a refused
context into a problem response:

```csharp
// from src/SmartDocs.Api/Composition/RetrievalScopeMiddleware.cs
RetrievalScope scope;
try
{
    scope = await scopes.BeginAsync(context.User, context.TraceIdentifier, context.RequestAborted).ConfigureAwait(false);
}
catch (RetrievalContextRequiredException)
{
    // ...
    await Results.Problem(
        title: "No retrieval context",
        detail: "The caller has no tenant, or is not entitled in this tenant; access is denied by default.",
        statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context).ConfigureAwait(false);
    return;
}
// ...
```

## Building the context: `ClaimsRetrievalScopeFactory.ResolveAsync`

Moved from the book chapter on 2026-11-25. The chapter keeps the rule (the token contributes the
tenant and the subject; the entitlement source contributes the rights); this is the code.

```csharp
// from src/SmartDocs.Security/Authorization/ClaimsRetrievalScopeFactory.cs
private async ValueTask<RetrievalContext> ResolveAsync(string tenantId, string subjectId, string requestId, CancellationToken cancellationToken)
{
    var current = await _entitlements.GetAsync(tenantId, subjectId, cancellationToken).ConfigureAwait(false);
    if (current is null || current.Disabled)
    {
        throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
    }
    // ...
    return new RetrievalContext
    {
        TenantId = tenantId,
        SubjectId = subjectId,
        Security = current.Security,
        Groups = current.Groups,
        AclPolicyVersion = current.PolicyVersion,
        IndexGeneration = active.GenerationId,
        // ...
    };
}
```

`Entitlements.PolicyVersion` is `"acl:"` plus the first 16 hex characters of
`KeyDigest.Of([ClearanceLevel, Office ?? "", Silo ?? "", Disabled ? "disabled" : "enabled", .. SortedGroups(Groups)])`.

## Replayed answers: `CitationReauthorizer.ReauthorizeAsync`

Moved from the book chapter on 2026-11-25.

```csharp
// from src/SmartDocs.Generation/Citations/CitationReauthorizer.cs
public async ValueTask<RagResponse> ReauthorizeAsync(
    // ...
{
    var replay = await ReauthorizeAsync(context, response.Citations, response.Sources, cancellationToken).ConfigureAwait(false);
    return replay.AnyDenied
        ? response with
        {
            Answer = WithheldAnswer,
            AnswerWithheld = true,
            Sources = replay.Sources,
            Citations = replay.Citations,
        }
        : response with { Sources = replay.Sources, Citations = replay.Citations };
}
```
