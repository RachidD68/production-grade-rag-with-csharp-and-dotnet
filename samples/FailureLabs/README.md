# FailureLabs: four production failures, broken and fixed (Chapter 28)

Each lab reproduces one failure that a RAG system meets in production, then shows
the SmartDocs components that prevent it. Every lab runs in two states:

- **Broken** composes a known-broken component. These live only in `Broken/`, and
  each file starts with a header that names the real defect it copies.
- **Fixed** composes the real `src/` components.

Every lab is offline and deterministic: offline hashing embeddings, the offline
extractive chat client, in-memory or temporary-folder stores. No model, no key and no
service are needed.

| Lab | Invariant | Broken (`Broken/`) | Fixed (`src/`) | Chapters |
|---|---|---|---|---|
| `filtered-ann-recall` | Recall@5 for a tenant that owns 2 % of the rows equals the exact recall of a search restricted to that tenant | `PostFilterAnnStore`: the best ef = 50 candidates over every tenant, then the tenant filter | `AuthorizedVectorStore`: tenant pre-filter, exit check through `DisclosureGuard`, over-fetch | 13, 14, 8 |
| `stale-generation` | After generation g2 is published, no new request is answered from text that only g1 holds | `LegacySecurityContextCacheScope` with the generation captured at startup, over `FirstResolutionAliasStore`, a reader that resolved the alias once | `ClaimsRetrievalScopeFactory` pins the generation per request, `GenerationRoutingVectorStore` opens its physical index, `RetrievalContextCacheScope` partitions by it | 25, 24 |
| `cross-tenant-cache` | Tenant B never receives an answer cached for tenant A | `LegacySecurityContextCacheScope`: clearance, office, silo and generation, no tenant | `RetrievalContextCacheScope` plus reauthorization of every hit through `DisclosureGuard` | 24, 13 |
| `orphans-after-restart` | After a restart, then a delete event, the document is not retrievable | `LegacyReingestService` over `InMemoryIndexedChunkRegistry`, re-created by the restart | `FileDocumentRegistry` reopened from disk, `DocumentPublicationService.UnpublishAsync`, then `CollectAsync` after the grace period | 5, 25 |

The fifth lab, a package pair that compiles but fails at run time, cannot live in
the solution. It is `samples/FailureLabs.VersionPair` (see its README).

## Run

```bash
dotnet run --project samples/FailureLabs -- list
dotnet run --project samples/FailureLabs -- cross-tenant-cache --variant broken
dotnet run --project samples/FailureLabs -- all --variant fixed
```

Exit code 0 means every lab that ran kept its invariant, 1 means at least one broke
it, and 2 is a usage error. Without `--variant`, each lab reads its own environment
variable (next section).

A broken run prints its evidence:

```
== cross-tenant-cache (broken) ==
invariant: Tenant B never receives an answer cached for tenant A.
  question: What does the travel policy say about flights?
  contoso.answerTenant: contoso
  contoso.cacheHit: False
  partitionShared: True
  fabrikam.cacheHit: True
  fabrikam.answerTenant: contoso
  fabrikam.repeatCacheHit: True
  fabrikam.repeatAnswerTenant: contoso
result: BROKEN
```

## Turn a test red

`tests/SmartDocs.FailureLabs.Tests` has three tests per lab:

- `Invariant_holds_for_the_selected_variant` runs the state that
  `LabVariantSelector.FromEnvironment` selects. It is green in CI.
- `Broken_variant_reproduces_the_failure` asserts that the broken state breaks the
  invariant, with the specific evidence, so the lab stays realistic.
- `Fixed_variant_restores_the_invariant`.

To watch the first one fail, select the broken state for one lab:

```bash
SMARTDOCS_LAB_CROSS_TENANT_CACHE=broken dotnet test tests/SmartDocs.FailureLabs.Tests
```

```powershell
$env:SMARTDOCS_LAB_CROSS_TENANT_CACHE = "broken"; dotnet test tests/SmartDocs.FailureLabs.Tests
```

The variable is `SMARTDOCS_LAB_` plus the lab name in upper case with `_` for `-`.
The value `broken` (any case) selects the broken state; anything else selects the
fixed one.
