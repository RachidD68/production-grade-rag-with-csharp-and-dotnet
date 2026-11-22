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
