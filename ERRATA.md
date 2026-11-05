# Errata — *Production-Grade RAG with C# and .NET*, first edition

This page lists confirmed errors in the first edition (MAF 1.20.0 baseline, branch
`edition-1`) and known issues in the companion code that ships with it. Every item was
checked against the code in this repository and against the primary source named.
All of them are corrected in the second edition.

Search the book for the quoted phrase to find each passage. Found something that is not
listed here? Please open an [errata report](../../issues/new?template=errata.yml).

*Last updated: 5 November 2026.*

---

## Part 1 — Errors in the book

### Contextual Retrieval figures (Preface, vocabulary primer, Chapters 1 and 4)

**The book says:** a "49% reduction in top-20 retrieval failures" came from prepending
generated context to each chunk before embedding; Chapter 1 calls it "the single biggest
tuning knob"; Chapter 4 says the benchmark used "legal, technical, and customer-support
corpora".

**Correction:** in Anthropic's published results (19 September 2024), contextual
*embeddings alone* cut the top-20 retrieval failure rate (1 − recall@20) by **35%**
(5.7% → 3.7%). Adding contextual **BM25** as well reached **49%** (2.9%), and adding a
reranker reached **67%** (1.9%). The datasets were codebases, fiction, arXiv papers and
science papers. These are relative reductions on Anthropic's data, not a result measured
on SmartDocs. Appendix F's mention of a `Ch04_ContextualRetrievalDemo` sample is wrong:
no such sample exists.

### "A 100-query golden eval gate on every pull request" (Preface, Chapters 1 and 20)

**Correction:** the repository ships an offline eval runner (`tools/eval-runner`) with a
**12-question** seed set. No pull-request workflow runs it: `ci-eval.yml` is a manual
placeholder, and the runner is invoked from the deployment pipeline. Chapter 20's
"promotion ratchet" is not automated either; `--write-baseline` is a manual step that
saves the current run.

### What the eval runner measures (Chapter 20)

**Correction:** `tools/eval-runner` grades the hand-written **reference answer** against
the retrieved passages, using a word-overlap stand-in judge. It does not run a generator.
Its faithfulness number therefore tracks retrieval coverage, not the quality of generated
answers. The sample output "faithfulness 0.872, 95% CI [0.831, 0.910]" is illustrative;
the real runner prints 0.958 on the seed set. Note also that `GenerationEvaluator` scores
an empty answer as faithfulness 1.0, so a faithfulness gate needs an answer-rate check
beside it.

### nDCG and precision units (Appendix I, Chapter 20)

**Correction:** `RetrievalEvaluator` computes DCG over *chunks* but the ideal DCG over
*documents*, and it counts duplicate chunks in Precision@K. Two chunks from the same
relevant document therefore score nDCG = 1 + 1/log₂3 ≈ **1.631**, above the [0, 1]
range Appendix I promises. Read "gold chunk" in Appendix I and Chapter 20 as "chunk from
a gold document", and treat nDCG values from this version as unreliable whenever a
document contributes several chunks.

### Test counts (Preface, Chapter 2, Appendix F)

**Correction:** "All 458 tests should pass on a clean clone" counts four live-service
integration tests (two Ollama, one Qdrant, one Azure AI Search) that return early and
report *passed* when their `RUN_*_INTEGRATION` variable is not set. Treat those four as
**not run** unless you started the service and set the variable.

### "Built the whole thing: Azure-deployable" (Preface, Chapters 1, 10 and 25)

**Correction:** `SmartDocs.Api` runs a **demonstration composition**: an in-memory vector
store seeded with five HR snippets and a dense retriever, with no reranker or graph
retriever. The `+graph` strategy label it can display does not mean graph retrieval ran.
Chapter 10's latency figures attributed to "the Azure profile" are illustrative. In
Chapter 25, the `featureGate.IsEnabled("reranking.enabled")` listing and the claim that
flag changes propagate live through App Configuration are not implemented.

### LazyGraphRAG date and claims (vocabulary primer, Chapters 1, 13, 16, 17)

**Correction:** Microsoft Research published LazyGraphRAG on **25 November 2024**, not in
late 2025. Chapter 17 builds a *simplified lazy-summarization retriever inspired by it*;
Microsoft's cost and quality figures come from their own protocol and are not reproduced
by the SmartDocs sample. In the SmartDocs version, index-time entity extraction still
costs the same LLM pass as eager GraphRAG; only the up-front summarization is removed, so
"LazyGraphRAG flatlines" and the "$1,800 vs $140, about a thousandfold" comparison do not
describe this implementation. The "Redis-backed `ISummaryCache` adapter" mentioned in
Chapter 17 does not exist in the repository (only `InMemorySummaryCache` ships).

### GDPR and EU AI Act wording (vocabulary primer, Preface, Chapters 1, 22, 24)

**Corrections:**

- *Citations* are an engineering control that supports traceability and review. The EU
  AI Act does not mandate a citation format.
- *GDPR erasure (Art. 17)*: respond **without undue delay and within one month**,
  extendable by two further months (Art. 12(3)), not "typically 30 days". Erasure has
  conditions and Art. 17(3) exceptions. An audit log is **not** automatically exempt from
  erasure; it needs a purpose-bound retention period. A request to erase is not a "DSAR",
  which is the Art. 15 access right.
- *EU AI Act timeline*: Chapter 24 describes the Digital Omnibus as "pending formal
  adoption". It has since been adopted; check the European Commission's AI Act
  implementation timeline for the current application dates of the high-risk
  obligations before relying on the dates in the book.
- *Erasure receipt*: `ErasureReceipt` is signed with HMAC-SHA256, so only the key holder
  can verify it. "Tamper-evident and re-verifiable" overstates it for a data subject or a
  regulator.

### Cost figures (Chapters 1, 17, 21, 22)

**Correction:** the per-query example in Chapter 1 is internally inconsistent ($2.50 per
million tokens makes ~1,000 tokens of context cost about $0.0025, not $0.012), and the
"~100× ratio won't change" claim does not hold once prompt caching or long-context price
tiers apply. Treat the PTU "~30M tokens per month" break-even, the "~25% lower" figure and
the ~88% cache hit rate in Chapter 21 as illustrative assumptions, not measured values.
`TokenPricing.Default` ($0.15 / $0.60 per million tokens) is used by the cost meters and
budget enforcement regardless of the deployed model; set prices for your deployment.

### Embedding migration (Chapter 22)

**Corrections:**

- The `Ch22_DriftAdapterMigration` sample trains and evaluates on the **same eight
  vectors**, and its "new model" is an exact rotation of about 69°. The 20% → 80% recall
  recovery is a controlled orthogonal-alignment demonstration, not "everyday minor-version
  drift".
- The index-side adapter avoids new embedding calls but still rewrites every vector and
  rebuilds the index; it is not "without re-indexing".
- A dimension change (for example 1,536 → 3,072) cannot use the adapter: `DriftAdapter.Train`
  throws. Re-embed, or request a smaller output with the embeddings `dimensions`
  parameter. The decision-table row "Adapter + re-normalize" and the
  3-small → 3-large exercise are wrong for that reason.
- `text-embedding-3-small` shipped in January 2024, not late 2023.

### Re-ingestion order (Chapter 22)

**Correction:** `DocumentReingestService` deletes the old chunks **before** embedding the
new ones. If embedding fails or is cancelled, the document disappears from search until a
retry succeeds. Its prior-id registry lives in memory, so after a restart orphans remain
and delete events do nothing. Positional chunk ids keep links resolvable, but they do not
prove that a citation still points at the same text.

### Resilience defaults (Chapters 2, 21, 25)

**Corrections:**

- Chapter 2 says the defaults of `AddStandardResilienceHandler()` are "3 retries,
  30-second total timeout, circuit breaker after 50% failure ratio over 30 seconds". The
  documented circuit-breaker default is a **10% failure ratio** over a 30-second sampling
  window **with a minimum throughput of 100 requests**, a 5-second break, plus a 10-second
  attempt timeout. (The 50% ratio in Chapter 25 is SmartDocs' own profile in
  `ResilienceWiring.StandardProfile`, not the framework default.)
- The named resilient `HttpClient`s registered in `SmartDocs.Api` are **not** passed to
  the Azure OpenAI or Ollama clients, which create their own transports. The breaker and
  the "cached answer still returns when the provider is down" behaviour are therefore not
  active in the shipped composition.

### Qdrant on Azure Container Instances (Chapter 25)

**Correction:** `deploy/modules/qdrant.bicep` mounts an **Azure Files** share as
`/qdrant/storage`. Qdrant requires block-level storage with a POSIX-compatible
filesystem and does not support network file systems. Do not use this module for
production data; use Azure AI Search, a VM or AKS deployment with managed disks, or a
managed Qdrant offering. The module deploys a single node, not a cluster, and its
snapshot sidecar does not reliably back up the collection.

### Agent framework details (Chapters 19 and 23)

**Corrections:**

- `ToolApprovalAgent.DefaultMaxAutoApprovalIterations` is **40**, not 10.
- `Microsoft.Agents.AI.Harness` has been a stable package since MAF **1.14.0**.

### Cross-references (Appendices A and F, Chapter 19)

**Corrections:** the `Ch16_VectorlessRetrieval` and `Ch17_LazyGraphRagDemo` samples ship
with the repository; read Appendix A's "build the deferred sample" challenges as "extend
the shipped sample". Chapter 19's "Chapter 10's RagPipeline ran a fixed five-stage flow"
should read "three-collaborator pipeline".

---

## Part 2 — Known issues in the companion code (first edition)

These affect anyone who adapts the code for real users. Items marked **security** can
expose data across users or clearance levels.

| Area | Issue | Workaround until the second edition |
|---|---|---|
| **Security** — caches | `ResponseCache` and `RetrievalCache` key entries on the normalized question only. Users with different clearances or tenants who ask the same question share one cached answer, including the source text. | Do not enable these caches across users with different access, or add the caller's access partition (and index version) to the key. |
| **Security** — MCP `search_and_rerank` | `SearchTool` retrieves and **reranks before** applying the security scope, so restricted text is sent to a hosted reranker and results can come back short. The scope is clearance/office/silo, not tenant isolation. | Pass the security filter to the vector store search (pre-filter) before reranking. |
| **Security** — `graph_search` / LazyGraphRAG | Synthetic graph summaries are always labelled `Internal`, even when built from restricted entities, and `graph_search` filters on that label. | Do not expose `graph_search` over graphs containing restricted entities. |
| Agents — memory | `SmartDocsMemoryProvider.InvokingCoreAsync` returns a context that is not merged with the incoming one, so the agent can lose the question, history, tools and instructions. | Override `ProvideAIContextAsync` / `StoreAIContextAsync` instead, or merge the incoming `AIContext` explicitly. |
| Agents — Mem0 | `Microsoft.Agents.AI.Mem0` 1.0.0-preview.251028.1 is a frozen 2025 preview that is not republished and predates the GA context-provider API. | Prefer `SmartDocsMemoryProvider` or MAF's `ChatHistoryMemoryProvider`. |
| Ingestion | `IngestEventConsumer` stops the host on the first failed event. | Catch and dead-letter failures in your own consumer. |
| Indexing | Query-indexing fan-out writes several vectors under the same `ChunkId`, so later vectors overwrite earlier ones; the Chapter 7 measurements for that strategy are affected. | Give each representation its own id. |
| Reranking | `AddSmartDocsReranking` is never called by the API, so switching `Mode` in configuration has no effect; a host that also gives `SearchTool` an `IReranker` reranks twice. | Register reranking once, in one place. |
| Caches | `EmbeddingCache` keys on the text hash only (not model or dimensions), with no TTL or size limit; question text appears in Redis key names. | Use one cache per embedding model and hash keys. |
| Evaluation | The eval runner passes when the baseline file is missing, matches the baseline by list position, and `--recall-threshold` compares hit rate. | Keep a committed baseline and review its diff. |

---

*The second edition (in preparation) fixes these issues in code, with tests, and updates
the text accordingly. First-edition readers can keep using this branch: `git switch edition-1`.*
