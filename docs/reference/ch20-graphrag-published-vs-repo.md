# Published GraphRAG versus the SmartDocs adaptation

Companion to Chapter 20, *GraphRAG and Deferred Graph Retrieval*. The chapter
teaches the repo's compact .NET pipeline (`DocumentToGraphPipeline`,
`GraphRagPipeline`, `CommunitySummaryIndexer`, `LazyGraphRagRetriever`). This page
collects, in one place, where that pipeline deliberately simplifies Microsoft
Research's published GraphRAG and LazyGraphRAG, and what you would build to close
each gap. None of the items below is implemented in the companion repository.

| Published design | SmartDocs today | To close the gap |
|---|---|---|
| Leiden community detection, multi-level | Connected components, one flat level (`GraphRagPipeline`) | Neo4j GDS Leiden (below) |
| Structured community reports with an importance rating | `CommunitySummary`: id, members, relations, summary text | Upgrade to a report with title, rating, explanation, findings |
| Claims (covariates) as a third extraction output | `EntityExtractor` emits entities and relations only | Add a claims pass |
| Global Search (map-reduce over reports) and DRIFT Search | Neither; indexed community summaries stand in for global search | Implement map-reduce over rated reports |
| Hierarchical drill-down | Not possible on one level | Leiden levels plus per-level summaries |
| LazyGraphRAG noun-phrase (non-LLM) concept extraction | One LLM extraction call per chunk, shared with eager mode | Swap the index-time extractor for a non-LLM concept extractor |

## Community detection: Leiden, not connected components

Microsoft's GraphRAG uses the Leiden algorithm (Traag, Waltman and van Eck, 2019),
which gives each entity a community id at every level, from fine (a project) to
coarse (a business domain); that hierarchy gives GraphRAG its multi-resolution
answers. Neo4j Graph Data Science exposes Leiden through Cypher (`gds.leiden.write`
with `includeIntermediateCommunities`), callable over Neo4j.Driver. Connected
components on a real corpus tend to produce one giant component, which is why
`GraphRagPipeline` caps every community prompt at `MaxPromptChars`
(`DefaultMaxPromptChars = 8_000`); if you hit that cap often, wire GDS Leiden in
at stage 4.

## Community reports

Published GraphRAG emits structured reports with a title, a summary, an importance
rating with an explanation, and findings; the importance rating is the score
global search's map step reads. The repo's `CommunitySummary` (id, members,
relations, summary text) is deliberately simplified. If you move to global search
at scale, upgrade it to a report with a rating and findings.

## The three query methods

- **Global Search** answers "what are the themes across the whole corpus?" with a
  map-reduce over all community reports at one hierarchy level: the map step
  scores points with each report's importance rating, the reduce step ranks and
  combines them. It reads many reports per query, so its per-query token cost is
  high.
- **Local Search** answers "tell me about this specific entity" by fanning out
  from the query's entities to their neighbors, relationships, covariates and
  source chunks. It walks the graph rather than embedding-matching text, and it is
  cheaper than global search.
- **DRIFT Search** (Dynamic Reasoning and Inference with Flexible Traversal,
  Microsoft Research, October 2024) combines the two: a primer over the top-K
  community reports, then local-search follow-ups on sub-questions. It wins when a
  query needs breadth and depth in one answer, at moderate to high cost.

The repo's `GraphRetriever` and `LazyGraphRagRetriever` are closest to local
search, and the indexed community summaries are a lightweight stand-in for global
search. For an eager, global-heavy workload, budget global search's per-query cost
in the query-time half of your cost model, not only the index-time half.

## Claims (covariates)

Canonical GraphRAG also extracts claims: factual statements about an entity, often
time-bounded and carrying a status ("Acme's MSA was active from 2024 to 2026"). A
flat community knows its members but not when each fact held. Adding a claims pass
(statement, subject entity, time bounds, status) lets the graph answer "what was
true last quarter".

## Hierarchical drill-down

Drilling from a broad Engineering community to a finer deployment community to a
single incident's chunk requires Leiden's multi-level communities; connected
components give one level, so the repo cannot drill. To build it, switch stage 4
to GDS Leiden, expose the summaries by level, and let the conversational rewriter
(Chapter 15) feed each follow-up a more specific query.

## `GraphRagPipeline.IndexAsync`, for reference

`IndexAsync` ingests chunks and then summarizes, one tenant at a time, only the
communities those chunks reached:

```csharp
// from src/SmartDocs.Retrieval/Graph/GraphRagPipeline.cs
public async Task<IReadOnlyList<CommunitySummary>> IndexAsync(
    IEnumerable<DocumentChunk> chunks,
    CancellationToken cancellationToken = default)
{
    ArgumentNullException.ThrowIfNull(chunks);
    var list = chunks.ToList();
    await _ingest.IngestAsync(list, cancellationToken).ConfigureAwait(false);

    var summaries = new List<CommunitySummary>();
    // Ordinal tenant order, unstamped chunks (null) first: a stable output order.
    foreach (var group in list
        .GroupBy(c => c.Metadata.TenantId, StringComparer.Ordinal)
        .OrderBy(g => g.Key, StringComparer.Ordinal))
    {
        // ... the group's chunks become excerpts for the prompts ...
        summaries.AddRange(await SummarizeAsync(group.Key, excerpts, cancellationToken).ConfigureAwait(false));
    }
    return summaries;
}
```
