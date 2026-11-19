# AuthorizationBoundaries — one guard at every trust crossing (Chapter 13)

```bash
dotnet run --project samples/AuthorizationBoundaries
```

Two tenants, `contoso` and `fabrikam`, both own a document `doc-1`. Contoso also owns
a finance-only budget (`doc-2`, access group `finance`) and a confidential plan
(`doc-3`). Subjects: `contoso/alice` (Internal, `finance`), `contoso/bob` (Internal),
`fabrikam/fiona` (Internal).

Each request begins an ambient `RetrievalContext` through
`ClaimsRetrievalScopeFactory`, from a principal carrying `tid` and the subject claim.
Tenant, clearance, groups, `AclPolicyVersion` and the pinned generation come from the
entitlement source and the active pointer, never from the question. Every trust
crossing calls the one `DisclosureGuard`, wrapped by `RecordingDisclosureGuard`,
which only prints:

| Boundary | Call site in the sample |
|---|---|
| `VectorSearch` | `AuthorizedVectorStore` (pre-filter, exit check, over-fetch) |
| `RetrievalCache` | `RetrievalCache` with `RetrievalContextCacheScope`: a hit is reauthorized, and the write path checks too |
| `ExternalReranker` | `AuthorizingReranker` in front of `HostedRerankerStandIn` (**a stand-in** for a hosted reranker) |
| `Citation` | `CitationReauthorizer`: a stored answer replayed later |

The MCP tools, agent tools, graph summaries, conversation memory and the response
cache call the same guard from their own hosts.

## What it shows

1. **Same document id, two tenants.** `contoso/doc-1#0@sha-…` and
   `fabrikam/doc-1#0@sha-…` are two storage keys in one physical index; each
   tenant's question retrieves its own policy.
2. **Nothing denied leaves the process.** Bob's candidate list (as a misconfigured
   hybrid retriever might return it) is cut to one row before the hosted reranker
   sees it: `WrongTenant`, `GroupNotGranted`, `ClearanceExceeded`, plus a
   `tenant-leak-prevented` incident.
3. **Revocation within the TTL.** The entitlement cache TTL is 30 s: the revocation
   SLA. Alice's `finance` grant is revoked at t+5 s inside one long-lived request.
   The budget is still served at t+20 s and denied at t+36 s: the cached hit is
   denied and evicted, the store denies the row, and nothing is written back while
   the entitlements have changed. A new request is built without the group.
4. **Replay.** Alice's t+0 answer replayed after the revocation is withheld
   (`RagResponse.AnswerWithheld`, citation `Withheld`); fiona replaying the same
   answer gets `WrongTenant` and an incident.

The clock is moved by hand; the models are the Core offline clients.

Observed output (abridged):

```
  [ExternalReranker] contoso/bob: permitted 1; denied fabrikam/doc-1#0@sha-2d470a408a73ce1c (WrongTenant), contoso/doc-2#0@sha-1819c02f4b9b45d3 (GroupNotGranted), contoso/doc-3#0@sha-ccb515a0a1a4640b (ClearanceExceeded)
t+20 s  budget sources: 1 (inside the TTL: still served from the guard's entitlement cache)
  [RetrievalCache] contoso/alice: permitted 1; denied contoso/doc-2#0@sha-1819c02f4b9b45d3 (GroupNotGranted); entitlements changed
  [VectorSearch] contoso/alice: permitted 1; denied contoso/doc-2#0@sha-1819c02f4b9b45d3 (GroupNotGranted); entitlements changed
t+36 s  budget sources: 0 (past the TTL: the cached hit is denied and evicted, and the store denies the row)
fiona (fabrikam) replays the same answer: withheld=True; citations: doc-2:Withheld
guard calls by boundary: VectorSearch 5, RetrievalCache 7, ExternalReranker 1, Citation 2
```
