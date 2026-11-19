using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// A simplified lazy-summarization graph retriever inspired by Microsoft
/// Research's LazyGraphRAG (November 2024). Nothing is summarized at index
/// time; at query time it:
///   1. extracts the query's seed entities (one LLM call),
///   2. traverses the graph to gather a candidate subgraph,
///   3. asks the chat model for a question-independent summary of just that
///      subgraph (one LLM call, skipped on a cache hit).
/// </summary>
/// <remarks>
/// <para>
/// Cost: this removes only the up-front community-summarization pass of eager
/// GraphRAG. The index is still built by <see cref="DocumentToGraphPipeline"/>,
/// which runs the same per-chunk LLM extraction as eager GraphRAG, so the
/// indexing cost is NOT Microsoft Research's reported ~0.1% (their indexer uses
/// NLP noun-phrase extraction with no LLM). Query cost rises by one
/// summarization call per distinct subgraph.
/// </para>
/// <para>
/// Caching: the summary prompt does not contain the question, so an
/// <see cref="ISummaryCache"/> keyed by <see cref="SubgraphSummaryKey"/>
/// (entity ids + entity content + prompt version + model id) can serve any
/// question that reaches the same, unchanged subgraph. Editing an entity, the
/// prompt or the model changes the key.
/// </para>
/// <para>
/// Authorization: the result's <see cref="DocumentMetadata"/> is derived from
/// the subgraph's <see cref="GraphProvenance"/> — the most restrictive
/// confidentiality level among its entities (unknown ⇒ <c>Confidential</c>),
/// with office / silo kept only when every entity agrees. It is recomputed on
/// every query and never cached. The whole summary takes that label: callers
/// must filter on it (as <c>graph_search</c> does), and a caller cleared below
/// any one entity receives no summary at all.
/// </para>
/// <para>
/// Tenancy: when constructed with an <see cref="IRetrievalContextAccessor"/>, every
/// traversal keeps only the entities whose <see cref="GraphProvenance.TenantKey"/>
/// provenance belongs to the current context's tenant alone, so a summary never
/// crosses tenants (an entity two tenants wrote facts about is dropped for both).
/// A call with no current context is denied
/// (<see cref="RetrievalContextRequiredException"/>). Without an accessor the
/// retriever does not filter by tenant; the result's metadata still carries the
/// derived tenant for the store-exit check.
/// </para>
/// <para>
/// Residual risk: the tenant filter runs on the RESULT of
/// <see cref="IGraphStore.TraverseAsync"/>, not inside the walk, because
/// <see cref="IGraphStore"/> has no tenant parameter. The breadth-first walk itself
/// still crosses other tenants' nodes and edges: with <c>P(A) -[B]- Q(B) -[B]- R(A)</c>,
/// tenant A's query on P returns R, which A can reach only through tenant B's facts.
/// No B content is shown, but the presence of R reveals that B's graph connects them
/// (an inference side channel). Closing it needs a tenant-aware traversal on the store
/// (filter nodes and edges per hop), which is left to a later change of
/// <see cref="IGraphStore"/>; until then, keep one graph per tenant where that matters.
/// </para>
/// <para>
/// At most ONE result is returned per query, whatever <c>topK</c> is.
/// </para>
/// </remarks>
public sealed class LazyGraphRagRetriever : IRetriever
{
    /// <summary>
    /// Version tag of the summary prompt; part of every
    /// <see cref="SubgraphSummaryKey"/>, so changing the prompt invalidates the
    /// cache. Bump it whenever <see cref="BuildPrompt"/> changes.
    /// </summary>
    public const string SummaryPromptVersion = "lazy-subgraph-summary/v2";

    private const string DocumentIdPrefix = "lazy-graph/";

    private readonly EntityExtractor _extractor;
    private readonly IGraphStore _graph;
    private readonly IChatClient _chat;
    private readonly ISummaryCache? _cache;
    private readonly IRetrievalContextAccessor? _contextAccessor;

    /// <summary>Traversal radius from the seed entities.</summary>
    public int MaxHops { get; }

    /// <summary>Create the retriever.</summary>
    /// <param name="extractor">Extracts the query's seed entities.</param>
    /// <param name="graph">The graph store traversed to assemble the subgraph.</param>
    /// <param name="chat">
    /// The chat client used to summarize the subgraph at query time. Its
    /// <see cref="ChatClientMetadata.DefaultModelId"/> (when reported) is part of
    /// the cache key.
    /// </param>
    /// <param name="maxHops">Traversal radius from the seed entities (default 2).</param>
    /// <param name="cache">
    /// Optional per-subgraph summary cache. When supplied, a question that
    /// reaches an identical subgraph reuses the cached summary and skips the LLM
    /// call; when <see langword="null"/>, every query is summarized afresh.
    /// </param>
    /// <param name="contextAccessor">
    /// Optional source of the current <see cref="RetrievalContext"/>. When supplied,
    /// the traversal is restricted to the context's tenant and a call without a
    /// context is denied.
    /// </param>
    public LazyGraphRagRetriever(
        EntityExtractor extractor,
        IGraphStore graph,
        IChatClient chat,
        int maxHops = 2,
        ISummaryCache? cache = null,
        IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);
        _extractor = extractor;
        _graph = graph;
        _chat = chat;
        MaxHops = maxHops;
        _cache = cache;
        _contextAccessor = contextAccessor;
    }

    /// <inheritdoc />
    public string Strategy => "lazy-graph-rag";

    /// <summary>
    /// Return the subgraph summary for <paramref name="query"/> as a single
    /// synthetic chunk, or an empty list when the query names no entity in the
    /// graph. <paramref name="topK"/> is validated but at most one result is
    /// ever returned.
    /// </summary>
    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        var summary = await SummarizeAsync(query, cancellationToken).ConfigureAwait(false);
        return summary is null ? [] : [new RetrievalResult(summary.Chunk, 1.0)];
    }

    /// <summary>
    /// Same as <see cref="RetrieveAsync"/>, but returns the full
    /// <see cref="SubgraphSummary"/> — key, member entity ids, source chunk ids
    /// and cache status — so callers can register dependencies for
    /// invalidation or write an audit trail. <see langword="null"/> when the
    /// query names no entity in the graph.
    /// </summary>
    public async Task<SubgraphSummary?> SummarizeAsync(string query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var tenantId = GraphTenancy.RequiredTenant(_contextAccessor);

        var extraction = await _extractor.ExtractAsync(query, cancellationToken).ConfigureAwait(false);
        var names = extraction.Entities.Select(e => e.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var traversed = await _graph.TraverseAsync(names, MaxHops, cancellationToken).ConfigureAwait(false);
        var subgraph = traversed
            .Where(e => !string.IsNullOrWhiteSpace(e.Id))
            .Where(e => GraphTenancy.Belongs(e, tenantId))
            .DistinctBy(e => e.Id, StringComparer.Ordinal)
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
        if (subgraph.Count == 0)
        {
            return null;
        }

        var modelId = _chat.GetService<ChatClientMetadata>()?.DefaultModelId;
        var key = SubgraphSummaryKey.Create(subgraph, SummaryPromptVersion, modelId);

        string? text = null;
        if (_cache is not null)
        {
            text = await _cache.TryGetAsync(key, cancellationToken).ConfigureAwait(false);
        }
        var fromCache = text is not null;

        if (text is null)
        {
            var response = await _chat.GetResponseAsync(BuildPrompt(subgraph), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            text = (response.Text ?? string.Empty).Trim();
            if (_cache is not null)
            {
                await _cache.SetAsync(key, text, cancellationToken).ConfigureAwait(false);
            }
        }

        var sourceChunkIds = subgraph.SelectMany(GraphProvenance.SourceChunkIds)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        return new SubgraphSummary(key, BuildChunk(key, subgraph, text), key.EntityIds, sourceChunkIds, fromCache);
    }

    // Question-independent by design: the question is NOT in the prompt, which
    // is what makes reusing the summary across questions correct. Provenance
    // keys are omitted from the text (they label the result; they are not facts).
    private static string BuildPrompt(IReadOnlyList<GraphEntity> subgraph)
    {
        var lines = subgraph.Select(e =>
        {
            var props = GraphProvenance.OrEmpty(e.Properties)
                .Where(p => !GraphProvenance.IsProvenanceKey(p.Key))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}={p.Value}")
                .ToList();
            return $"- {e.Type}: {e.Name}" + (props.Count == 0 ? "" : " (" + string.Join("; ", props) + ")");
        });

        return "Summarize the following subgraph as one concise, question-independent paragraph " +
               "that states the facts it contains about each entity. Reply with ONLY the summary.\n\n" +
               "Subgraph:\n" + string.Join("\n", lines);
    }

    private static DocumentChunk BuildChunk(SubgraphSummaryKey key, List<GraphEntity> subgraph, string text)
    {
        // Stable and distinct per subgraph content: the first 16 hex chars of the key.
        var documentId = DocumentIdPrefix + key.Value[..16];
        var meta = GraphProvenance.DeriveMetadata(subgraph, documentId, "GraphSummary", "lazy-graph-rag",
            $"LazyGraphRAG summary of {subgraph.Count} entities");
        return new DocumentChunk(documentId + "#0", documentId, 0, text, 0, text.Length, meta);
    }
}

/// <summary>A LazyGraphRAG subgraph summary with its identity and provenance.</summary>
/// <param name="Key">The cache key the summary is stored under.</param>
/// <param name="Chunk">
/// The synthetic chunk (id <c>lazy-graph/{key[..16]}#0</c>) whose metadata
/// carries the most restrictive classification of the subgraph.
/// </param>
/// <param name="EntityIds">The ordinal-sorted ids of the summarized entities.</param>
/// <param name="SourceChunkIds">
/// The source chunks the entities were extracted from, accumulated across
/// ingest runs (see <see cref="GraphProvenance.SourceChunkIds"/>); empty for
/// entities written without provenance. Register the summary's
/// <see cref="DocumentChunk.DocumentId"/> against these to invalidate cached
/// answers when a source document changes.
/// </param>
/// <param name="FromCache">Whether the text came from the <see cref="ISummaryCache"/>.</param>
public sealed record SubgraphSummary(
    SubgraphSummaryKey Key,
    DocumentChunk Chunk,
    IReadOnlyList<string> EntityIds,
    IReadOnlyList<string> SourceChunkIds,
    bool FromCache);
