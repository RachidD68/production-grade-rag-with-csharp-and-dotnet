# ContextualRetrievalDemo — the contextual-retrieval ladder

Four rungs measured at **passage level** over the ladder's own corpus:

1. Plain chunks, dense retrieval.
2. Contextual embeddings: each chunk is embedded with its context.
3. Plus contextual BM25 (`SparseRetriever`), fused with `RrfMerger` (k = 60).
4. Plus a reranker over the fused top 20.

```bash
dotnet run --project samples/ContextualRetrievalDemo                        # offline, prints the table
dotnet run --project samples/ContextualRetrievalDemo -- --out ladder-out    # also writes the run records
dotnet run --project samples/ContextualRetrievalDemo -- --contextualizer configured
```

## Data

The ladder does not use the HR gold set or `EvalCorpus`, which stay pinned by
`data/eval-sets/smartdocs-hr.manifest.json`. It has its own data:

| File | What it holds |
|---|---|
| `data/ladder/corpus/*.md` | 12 synthetic Contoso policies (HR, IT, Finance, Facilities). Each has a Purpose section and four sections whose headings repeat in every document: Eligibility, Exceptions, Approval, Limits. |
| `data/eval-sets/contextual-ladder.jsonl` | 48 cases, four per document. Each names one relevant passage: `{ "documentId", "sectionPath" }`. |
| `data/eval-sets/contextual-ladder.manifest.json` | The HR manifest format: `jsonlSha256`, `corpusFingerprint` over the chunked ladder corpus, `k = 5`. |

A section cannot be told apart from the same section of another policy without
its document context: the bodies say "a request" or "the float", and only the
title names the policy. The files are rendered from the authoring table in
`LadderCorpusTemplate.cs` (`--write-data <repository root>`), and a unit test keeps
them identical to it. The sample refuses data that does not match its manifest.

Every chunk comes from `RecursiveCharacterChunker` (paragraph boundaries, 400
characters), and `SectionLocatorChunker` stamps `EvidenceLocator.SectionPath` on it.
`PassageMetrics` counts a chunk as relevant when its document id and section path
match the qrel, so the gold set stays valid whatever the chunker.

## Modes

| Rung | `offline` (default) | `configured` |
|---|---|---|
| 1 | `HashingEmbeddingGenerator` (bag of words) | same |
| 2 | `DocumentHeaderContextualizer`: title + section path prepended, **an offline proxy for an LLM-written context** | `ContextualChunker` over the configured `IChatClient` |
| 3 | `SparseRetriever` + `RrfMerger` over the contextual text | same |
| 4 | `OnnxCrossEncoderReranker` over `LexicalCrossEncoderModel`, **a lexical stand-in for a cross-encoder** | `LlmRerank` over the configured `IChatClient` |

`configured` reaches Ollama (`OLLAMA_ENDPOINT`, default `http://localhost:11434`;
`OLLAMA_CHAT_MODEL`, default `llama3.2`). Before the run it asks the server for its
installed models (`GET /api/tags`) and exits with code 2 when the server is not
reachable or the chat model is not installed (a name without a tag means `:latest`).
Embeddings stay on the hashing embedder in both modes, so only the contextualizer
and the reranker change.

## Output

Per rung: passage Recall@5 with its Wilson 95% interval (one passage per case, so
recall is a proportion), MRR, nDCG@5, the failure rate (1 − Recall@5) and a
`PairedComparer` comparison with the previous rung (fixed / broken cases and the
McNemar p-value). With `--out`, each rung is also an `EvalRunRecord` JSONL file
(`rung-N-<key>.jsonl`, readable with `JsonlEvalRunReader`) and the table is written
to `ladder-report.md`. The run records are retrieval only: a case passes when its
section is in the top 5, and no answer is generated or judged.

> **Warning: part of the rung-2 gain is built into the measurement.** Offline, rung 2
> prepends the title *and the section path* to every chunk, and a qrel is matched on
> that same section path: the header carries the exact label the scorer checks, and
> the section headings repeat in every policy. Part of the offline
> jump from 0.500 to 0.792 Recall@5 comes from this overlap between the label and the
> qrels, not from better context. Read rung 2 as an upper bound of what a
> title-and-heading header buys on this corpus; an LLM-written context (`configured`)
> does not copy the label verbatim.

The table is titled **"SmartDocs measurement (offline proxy), not a reproduction
of Anthropic's 35 / 49 / 67 % result."** In `configured` mode the title names the
client instead: `SmartDocs measurement (configured client: Ollama <model>), …`.
The numbers are what this corpus and these stand-ins give; the tests do not assert
that any rung improves on the last.
