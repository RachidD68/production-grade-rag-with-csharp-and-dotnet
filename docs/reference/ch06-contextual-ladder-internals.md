# Chapter 6 reference: inside the ContextualRetrievalDemo ladder

Companion to *Chunking and Contextual Retrieval* (second edition, Chapter 6).
The chapter explains the four rungs, the passage-level qrels and how to read
the result table. This page holds the code-level detail of how the sample
(`samples/ContextualRetrievalDemo`) keeps the rungs comparable.

## Stamping section paths onto chunks

`PassageMetrics` (`src/SmartDocs.Evaluation/Runs/PassageMetrics.cs`) counts a
retrieved chunk as relevant only when its document id and its
`EvidenceLocator.SectionPath` match a `PassageQrel`. A chunk with no section
path never matches. The sample therefore wraps its plain chunker in
`SectionLocatorChunker`, which stamps the heading in effect at each chunk's last
non-blank character:

```csharp
// from samples/ContextualRetrievalDemo/SectionLocatorChunker.cs
            yield return chunk with
            {
                Locator = new EvidenceLocator(
                    chunk.StartCharOffset, chunk.EndCharOffset,
                    SectionPath: SectionAt(headings, LastContentOffset(document.Content, chunk))),
            };
```

Every rung starts from the same plain chunker: a `RecursiveCharacterChunker` at
400 characters on paragraph boundaries, wrapped in `SectionLocatorChunker`. The
chunk boundaries are therefore frozen across the ladder.

## The offline stand-ins

The default run needs no model or network. Each model is replaced by a
deterministic stand-in, and the output labels each one:

| Rung | Real component | Offline stand-in |
|---|---|---|
| Dense side (all rungs) | An embedding model | A bag-of-words hashing embedder |
| 2 | `ContextualChunker` with an LLM | `DocumentHeaderContextualizer` (title + section path) |
| 4 | A cross-encoder reranker | A lexical-overlap scorer |

`DocumentHeaderContextualizer` writes what the document already says about
itself instead of asking an LLM, and keeps the chunk's id, offsets and locator
the same way `ContextualChunker` does:

```csharp
// from samples/ContextualRetrievalDemo/OfflineStandIns.cs
internal sealed class DocumentHeaderContextualizer(IChunker inner) : IChunker
{
    // ...
        await foreach (var raw in _inner.ChunkAsync(document, cancellationToken).ConfigureAwait(false))
        {
            var header = raw.Locator?.SectionPath is { Length: > 0 } section
                ? $"{document.Metadata.Title} > {section}"
                : document.Metadata.Title;
            yield return raw with { Text = $"{header}\n\n{raw.Text}" };
        }
    // ...
}
```

`--contextualizer configured` swaps in the real `ContextualChunker` and an LLM
reranker (`LlmRerank`) over Ollama, with the same embedder. Without a reachable
Ollama the sample refuses and exits with code 2.

## Evidence is built from the plain chunk

The run records name the source slice, so the evidence hash covers the original
text, not the added context:

```csharp
// from samples/ContextualRetrievalDemo/ContextualLadder.cs
            // Evidence names the source slice, so its hash is over the original text, not the added context.
            Evidence: [.. top.Select(r => (plainById.TryGetValue(r.Chunk.ChunkId, out var plain) ? plain : r.Chunk).ToEvidence())],
```

## Data and manifest

- Corpus: `data/ladder/corpus`, 12 synthetic Contoso policies, 108 chunks.
- Gold set: `data/eval-sets/contextual-ladder.jsonl`, 48 cases, one relevant
  passage (document id + section path) each.
- A manifest pins the corpus fingerprint and the JSONL hash; the sample refuses
  to run on data that does not match.
- `-- --out ladder-out` writes each rung as a JSONL run record next to a
  `ladder-report.md`.
