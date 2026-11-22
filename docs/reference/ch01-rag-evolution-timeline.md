# Chapter 1 reference: the RAG evolution timeline

Chapter 1 (*Choosing RAG for the Right Problem*) gives a short tour of how RAG
grew from one paper into a family of techniques. This page keeps the longer
version, with the dates and the published numbers, that the chapter used to
carry. Every number below is the authors' own published result on their own
datasets; none was reproduced in this repository.

## 2020: the original RAG paper

Lewis and colleagues at Facebook AI Research paired a neural retriever with a
generator and trained them together. Their shape (embed the query, retrieve the
top-K passages, generate from them) is still the core of most production
systems.

## 2022 to 2024: the enhancement era

- **HyDE** (late 2022) retrieved against a hypothetical answer instead of the
  question.
- **RAG-Fusion** merged several query variants with reciprocal rank fusion.
- **Self-RAG** (2023) trained the model to decide when to retrieve and to
  critique its own output.
- **CRAG** (early 2024) graded retrieved results and fell back to other sources
  when none passed.
- The **BRIGHT** benchmark (2024) evaluates reasoning-heavy retrieval.

The book's enhancements chapter keeps only the techniques that improve a
measured baseline on Contoso's questions, including reasoning-heavy retrieval of
the kind BRIGHT evaluates.

## September 2024: Anthropic's Contextual Retrieval

The technique prepends a short, model-generated description to each chunk
before indexing. In Anthropic's experiments, on Anthropic's datasets:

| Technique stack | Reduction in top-20 retrieval failure rate |
|---|---|
| Contextual embeddings | 35% |
| + contextual BM25 | 49% |
| + a reranker | 67% |

The chunking chapter measures each step of that ladder on SmartDocs data
(`samples/ContextualRetrievalDemo`).

## 2024 to 2025: multimodal RAG

Ingestion of scanned pages, figures and tables, with a page-and-region locator
for every piece of evidence; the multimodal chapter builds that path.

## Graphs

- **KAG** (Knowledge-Augmented Generation, Ant Group, September 2024) pushed
  structured knowledge graphs with explicit reasoning steps.
- **LazyGraphRAG** (Microsoft Research, announced 25 November 2024) defers the
  expensive summarization of graph communities to query time, bringing indexing
  cost down to that of plain vector RAG: about 0.1% of full GraphRAG's,
  according to Microsoft.

The graph-data chapter builds the graph; the GraphRAG chapter asks when graphs
actually help (`samples/LazyGraphRagDemo`).

## 2025: agentic RAG and memory

The model becomes the orchestrator, deciding whether to search the vector
store, the graph, or nothing at all. Memory libraries such as Letta, Mem0 and
Zep added recall across conversations. The agents chapter builds a bounded
version of both on the Microsoft Agent Framework.

## Adjacent: Code Mode is not a skill

Cloudflare's "Code Mode" (2025), where the model writes a short sandboxed
program against a typed API that wraps the tools, is an execution strategy for
tool calls. It is neither MCP nor an Agent Skill, and like both it grants no
authority: authorization belongs in code, at the boundary.
