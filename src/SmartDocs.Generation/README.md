# SmartDocs.Generation

Answer generation for the **SmartDocs** RAG stack — the companion library to
*Production-Grade RAG with C# and .NET*.

The prompt-template engine, the grounded `RagPipeline`, and the citation/audit shapes
that turn retrieved context into a cited answer. A support package consumed by the
evaluation and operations layers.

## Install

```bash
dotnet add package SmartDocs.Generation
```

## Citations, evidence and replay

- Every parsed citation pins the row it cites: chunk-text hash, offsets, tenant,
  document version and index generation. `Citation.Evidence` projects that pin as an
  `EvidenceIdentity`. The projection keeps the offsets only, not the page, region or
  section of the chunk's locator, so match a citation against `RetrievedEvidence` or a
  current row with `CitationEvidence.Pins` (storage key plus hash), never with `==`.
- A fresh answer cites only the sources it was given. A replayed answer goes through
  `CitationReauthorizer` (boundary `Citation`). A citation the caller may no longer
  see becomes `CitationStatus.Withheld`, with its claim text and title blanked.
  Replay fails closed on the answer: when any source is denied, cited or not
  (`CitationReplay.AnyDenied`), every claim text is blanked and the replayed
  `RagResponse` carries `CitationReauthorizer.WithheldAnswer` with `AnswerWithheld = true`.
- `CitationGroundingPipeline` writes one `AuditEntry` per answer. With a retrieval
  context, the entry records `RequestId`, `AclPolicyVersion`, `IndexGeneration` and
  `RetrievedEvidence`, and `UserId` is the authenticated principal.

## License

MIT © Rachid Dahir
