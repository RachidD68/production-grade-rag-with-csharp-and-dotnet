# Chapter 27 reference: high-risk conformity steps, the Annex IV dossier and catalog tooling

Companion to *Governance and Evidence of Compliance* (Chapter 27 of the second
edition). The chapter keeps the intended-use statement, the citation and audit
evidence, the erasure pipeline and the signed receipt; this page keeps the
high-risk procedural detail and the dated tooling note that moved out of it.
Nothing here is legal advice: read the articles with your counsel, and re-check
the dates before you ship.

## Conformity assessment, CE marking and EU-database registration

On the high-risk side of the EU AI Act (Regulation (EU) 2024/1689), the hard
part is the conformity program that makes the system legally placeable on the
EU market. It runs in a fixed sequence and takes months:

1. **Conformity assessment (Article 43):** by internal control or, for some
   categories, with a notified body.
2. **Technical documentation (Article 11 and Annex IV):** the dossier below.
3. **EU declaration of conformity (Article 47):** the provider's signed
   statement.
4. **CE marking (Article 48).**
5. **Registration (Article 49, database under Article 71):** before placing the
   system on the market or into service.

The program presumes the engineering evidence already exists. Build it as you
build the system, and conformity becomes assembly rather than archaeology.

## Annex IV technical documentation is not the model card

For a high-risk system the model card is one artifact inside the technical
documentation required by Article 11 and specified in Annex IV. Shipping the
card alone and assuming compliance is a common and expensive mistake. The
dossier also includes:

- **A general description:** purpose, provider, versions in scope, and the
  surrounding hardware and software.
- **Design specifications:** the architecture and the rationale for its key
  choices.
- **Data-governance evidence:** the Article 10 work, which for RAG includes the
  corpus and the evaluation sets.
- **Risk-management records:** the Article 9 risks, mitigations and
  residual-risk acceptance.
- **The post-market monitoring plan.**

## Catalog tooling is moving under your feet

On 12 November 2026 Microsoft announced the retirement of Purview Data
Governance (end of support 12 November 2027) in favor of the Fabric and
OneLake catalog; Purview's data-security features are not affected. SmartDocs
takes its lineage from the document contracts and hashes recorded at ingestion
and from the generation registry, so an external catalog is only a view and a
retirement stays a migration. This is a product-status note as of November
2026, not something the repository tests.

## What the deployment templates do and do not do for audit retention

`deploy/modules/storage.bicep` provisions an `audit-archive` blob container with
an immutability policy (`immutabilityPeriodSinceCreationInDays: 2555`,
`allowProtectedAppendWrites: true`). No shipped `IAuditSink` writes to it: the
library ships only `FileAuditSink` (`src/SmartDocs.Security/Audit/AuditLog.cs`),
so the durable sink that appends audit rows and checkpoint heads to that
container is host code you add. Until you add it, the platform enforces a
retention policy on an empty container, not on your audit log.

## The erasure tombstone record and log

`GenerationAwareErasureStore` appends one `ErasureTombstone` per document to the
append-only `IErasureTombstoneLog` under the request id before it deletes
anything; publish and rollback re-apply every tombstone past a generation's
erasure watermark before the pointer moves.

```csharp
// from src/SmartDocs.Core/Registry/ErasureTombstones.cs
public sealed record ErasureTombstone(
    long Sequence,
    string ReceiptId,
    string TenantId,
    string DocumentId,
    IReadOnlyList<string> ChunkIds,
    DateTimeOffset ErasedUtc);

public interface IErasureTombstoneLog
{
    ValueTask<long> AppendAsync(ErasureTombstone tombstone, CancellationToken cancellationToken = default);

    IAsyncEnumerable<ErasureTombstone> ReadSinceAsync(long afterSequence, CancellationToken cancellationToken = default);
}
```

## Legal sources checked for the chapter (2026-11-25)

- **AI Act timeline.** The Commission's AI Act page
  (https://digital-strategy.ec.europa.eu/en/policies/regulatory-framework-ai,
  last updated 25 November 2026) gives: prohibited practices and AI literacy from
  2 February 2025; GPAI and governance from 2 August 2025; general application
  and Article 50 from 2 August 2026; Annex III high-risk from 2 December 2027 and
  Annex I high-risk from 2 August 2028, both moved by the AI Omnibus, which it
  says entered into force on 27 July 2026.
- **Digital Omnibus on AI** is Regulation (EU) 2026/1744, published in the
  Official Journal on 24 July 2026. Systems generating synthetic content that
  were on the market before 2 August 2026 have until 2 December 2026 for the
  Article 50(2) marking duty (law-firm summaries of the published text, e.g.
  Orrick, July 2026; Cuatrecasas; Garrigues). Garrigues reports that the AI
  literacy duty now centers on adopting measures that support literacy; the
  Commission page does not describe that change, so read the consolidated
  Article 4 yourself.
- **AI Act articles** (EUR-Lex, Regulation (EU) 2024/1689, and the Commission's
  AI Act Service Desk): Article 25 (rebranding, substantial modification or a
  change of intended purpose that makes a system high-risk turns the actor into
  a provider); Article 26(6) (deployer logs kept at least six months); Article 27
  (FRIA for bodies governed by public law, private entities providing public
  services, and deployers of Annex III points 5(b) and (c)); Article 43
  (internal control for Annex III points 2 to 8); Article 73 (15 days; 10 days
  after a death; 2 days for a widespread infringement or an Article 3(49)(b)
  critical-infrastructure incident; an incomplete initial report is allowed);
  Article 86 (explanation of an Annex III deployer decision, point 2 excluded).
- **GDPR** (EUR-Lex, Regulation (EU) 2016/679): Article 6(1) six lawful bases;
  Article 12(3) one month, extendable by two further months with notice and
  reasons inside the first month; Article 17(3) exceptions (a) to (e); Article 30
  records of processing; Article 33(1) 72 hours where feasible, unless the
  breach is unlikely to result in a risk; Article 34 communication when the risk
  is high; Article 35 DPIA before processing likely to result in a high risk.

## Details that moved out of the chapter (2026-11-25)

- `CitationPipeline.ExtractCitations` maps each `[Source N]` marker to a
  `Citation` pinning chunk id, document id, tenant, document version, index
  generation and the SHA-256 of the chunk text; a marker with no source becomes
  an `InvalidMarker` citation. The `ChainStep` also reports the generation the
  answer read, so a re-embedding of the same version is not mistaken for changed
  evidence. The sample's trace for `q-1001` prints
  `[Source 1] hr-001#0 ... signature valid: True, generation g-20261120-002`.
- A permitted citation whose row hash changed comes back from
  `ExplanationPanel.RenderReplayAsync` as `ChangedSinceAnswer`, not `Withheld`.
- `ErasureExtension` refuses an empty reason. `GenerationAwareErasureStore`
  refuses to run without a recorded tenant (`InMemorySubjectDataInventory.SetTenant`
  in the sample) and skips a `Failed` generation only when its provisioner's
  `ExistsAsync` reports no physical index (`indexAbsent` on the receipt).
- The full per-store erasure output of the sample also lists `document-records`
  (1), `chunk-lookup` (1), `graph-store` (1), `conversation-state` (1) and
  `agent-sessions` (2), each `remaining 0 verified True`.
- For an EU deployment the usual Microsoft baseline is the EU Data Boundary
  (customer data and processing within the EU and EFTA); the templates'
  `dataResidency` parameter takes `eu` or `us`.
