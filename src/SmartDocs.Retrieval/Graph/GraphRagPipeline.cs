using System.Text;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Microsoft GraphRAG 1.0-style community summaries (the eager variant), in
/// compact form, over the ONE graph that <see cref="DocumentToGraphPipeline"/>
/// writes. At index time:
///   1. <see cref="DocumentToGraphPipeline"/> extracts entities and relations per
///      chunk (one LLM call per chunk) and writes them to the
///      <see cref="IGraphStore"/>, stamped with <see cref="GraphProvenance"/>;
///   2. the graph is read back through <see cref="IGraphReader"/>, and
///      communities are detected — connected components over the stored edges, a
///      stand-in for Leiden;
///   3. each community is summarized via <see cref="IChatClient"/> from its
///      members, the relations between them and (when the chunks are in hand)
///      excerpts of the source chunks, within a fixed prompt budget.
/// </summary>
/// <remarks>
/// <para>
/// One extraction feeds both modes. <see cref="LazyGraphRagRetriever"/> traverses
/// the same store, so a graph built for lazy GraphRAG can be summarized eagerly
/// with <see cref="SummarizeCommunitiesAsync"/>, with no second extraction. Pass
/// the same store as the ingest pipeline's <see cref="IGraphStore"/> and as the
/// <see cref="IGraphReader"/>.
/// </para>
/// <para>
/// At query time the consumer searches over the community summaries — see
/// <see cref="CommunitySummaryIndexer"/>, which upserts them into a vector store.
/// Members carry the <see cref="GraphProvenance"/> of their source chunks, plus
/// that of every relation of the community that touches them (the edge is a fact
/// shown in the prompt), so a persisted summary inherits the most restrictive
/// classification of every chunk whose entities or relations reached its prompt,
/// and a tenant only when every one of those chunks belongs to it.
/// </para>
/// <para>
/// Tenancy: a community whose provenance names a tenant but no single owner (two
/// tenants wrote facts about it) is WITHHELD: it is never sent to the chat client
/// and no summary is returned for it, so one prompt never mixes two tenants' facts.
/// A community with no tenant provenance at all (pre-tenancy, unstamped sources) is
/// still summarized, labelled with no tenant, which every <c>RetrievalContext</c>
/// denies. <see cref="IndexAsync"/> summarizes one tenant at a time, the tenants of
/// the chunks it ingests, and only the communities those chunks reached.
/// </para>
/// <para>
/// Connected components on a real corpus often produce one giant component.
/// The prompt is therefore capped at <see cref="MaxPromptChars"/>: members,
/// relations and excerpts each get a share of the budget, and what does not
/// fit is replaced by an explicit "N more … not shown" line. The summary of a
/// giant component is thus a summary of a sample of it; a real deployment
/// should split such components (Leiden / hierarchical communities) instead.
/// </para>
/// </remarks>
public sealed class GraphRagPipeline
{
    /// <summary>Default prompt budget per community, in characters (≈2k tokens).</summary>
    public const int DefaultMaxPromptChars = 8_000;

    private const int MaxExcerptChars = 600;
    private const string Header =
        "Summarize this community of related entities in two or three sentences. " +
        "Use only the facts below.\n\n";

    private readonly DocumentToGraphPipeline _ingest;
    private readonly IGraphReader _graph;
    private readonly IChatClient _chat;

    /// <summary>Create the pipeline.</summary>
    /// <param name="ingest">The one extraction: writes entities and relations to the graph store.</param>
    /// <param name="graph">Reads the same graph back (normally the store <paramref name="ingest"/> writes).</param>
    /// <param name="chat">The chat client that writes the community summaries.</param>
    /// <param name="maxPromptChars">
    /// Upper bound on the length of each community-summary prompt
    /// (default <see cref="DefaultMaxPromptChars"/>; minimum 1,000).
    /// </param>
    public GraphRagPipeline(DocumentToGraphPipeline ingest, IGraphReader graph, IChatClient chat, int maxPromptChars = DefaultMaxPromptChars)
    {
        ArgumentNullException.ThrowIfNull(ingest);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPromptChars, 1_000);
        _ingest = ingest;
        _graph = graph;
        _chat = chat;
        MaxPromptChars = maxPromptChars;
    }

    /// <summary>Upper bound on the length of each community-summary prompt, in characters.</summary>
    public int MaxPromptChars { get; }

    /// <summary>One community summary keyed by an arbitrary community id.</summary>
    /// <param name="CommunityId">Ordinal id: <c>community-{n}</c> for a whole-graph read, <c>{tenantId}/community-{n}</c> for a tenant-scoped one.</param>
    /// <param name="Members">
    /// Every member entity (not only those that fit in the prompt), with the
    /// <see cref="GraphProvenance"/> of its source chunks and of the community
    /// relations that touch it.
    /// </param>
    /// <param name="Summary">The model's summary.</param>
    public sealed record CommunitySummary(string CommunityId, IReadOnlyList<GraphEntity> Members, string Summary)
    {
        /// <summary>Relations whose both endpoints are members of the community.</summary>
        public IReadOnlyList<GraphRelation> Relations { get; init; } = [];
    }

    /// <summary>
    /// Eager mode: ingest <paramref name="chunks"/> (one extraction, written to the
    /// <see cref="IGraphStore"/>), then summarize the communities those chunks
    /// reached, read back through <see cref="IGraphReader"/> one tenant at a time:
    /// one pass per distinct <see cref="DocumentMetadata.TenantId"/> of the chunks
    /// (a tenant-scoped read for a stamped tenant, the whole graph for unstamped
    /// chunks). Communities no ingested chunk reached are neither re-summarized nor
    /// returned, so the cost is bounded by what was ingested, not by the graph. The
    /// prompts include excerpts of these chunks; sources from earlier runs appear as
    /// members and relations only. A community that mixes tenants is withheld.
    /// </summary>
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
            var excerpts = new Dictionary<string, DocumentChunk>(StringComparer.Ordinal);
            foreach (var chunk in group)
            {
                excerpts.TryAdd(chunk.ChunkId, chunk);
            }
            summaries.AddRange(await SummarizeAsync(group.Key, excerpts, cancellationToken).ConfigureAwait(false));
        }
        return summaries;
    }

    /// <summary>
    /// Summarize the communities of whatever is already in the graph, with no
    /// extraction: eager summaries on top of a graph built for lazy GraphRAG. The
    /// graph keeps source chunk ids, not source text, so these prompts carry members
    /// and relations but no excerpts.
    /// </summary>
    /// <param name="tenantId">
    /// Summarize only this tenant's entities and relations (community ids are then
    /// <c>{tenantId}/community-{n}</c>); <see langword="null"/> summarizes the whole
    /// graph (ids <c>community-{n}</c>), and a community that mixes tenants is then
    /// withheld: no summary, and no call to the chat client.
    /// </param>
    /// <param name="cancellationToken">Cancels the read and the summary calls.</param>
    public Task<IReadOnlyList<CommunitySummary>> SummarizeCommunitiesAsync(
        string? tenantId = null,
        CancellationToken cancellationToken = default) =>
        SummarizeAsync(tenantId, excerpts: null, cancellationToken);

    // excerpts: null => every community, no excerpts (SummarizeCommunitiesAsync);
    // otherwise only the communities with a member sourced from one of these chunks.
    private async Task<IReadOnlyList<CommunitySummary>> SummarizeAsync(
        string? tenantId,
        Dictionary<string, DocumentChunk>? excerpts,
        CancellationToken cancellationToken)
    {
        // 1. Read the graph back.
        var entitiesById = new Dictionary<string, GraphEntity>(StringComparer.Ordinal);
        await foreach (var e in _graph.ReadEntitiesAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(e.Id))
            {
                entitiesById[e.Id] = e;
            }
        }
        var relations = new List<GraphRelation>();
        var adjacency = entitiesById.Keys.ToDictionary(
            id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        await foreach (var r in _graph.ReadRelationsAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            // An edge to an entity outside the read (another tenant) is not part of it.
            if (adjacency.TryGetValue(r.FromId, out var fromSet) && adjacency.TryGetValue(r.ToId, out var toSet))
            {
                relations.Add(r);
                fromSet.Add(r.ToId);
                toSet.Add(r.FromId);
            }
        }

        // 2. Communities = connected components (stand-in for Leiden), in id order.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var communities = new List<List<string>>();
        foreach (var node in adjacency.Keys.Order(StringComparer.Ordinal))
        {
            if (visited.Contains(node))
            {
                continue;
            }
            var component = new List<string>();
            var stack = new Stack<string>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!visited.Add(cur))
                {
                    continue;
                }
                component.Add(cur);
                foreach (var n in adjacency[cur])
                {
                    stack.Push(n);
                }
            }
            component.Sort(StringComparer.Ordinal);
            communities.Add(component);
        }

        // 3. Summarize each community from grounded, size-capped input.
        var summaries = new List<CommunitySummary>();
        for (int i = 0; i < communities.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var memberIds = new HashSet<string>(communities[i], StringComparer.Ordinal);
            var internalRelations = relations
                .Where(r => memberIds.Contains(r.FromId) && memberIds.Contains(r.ToId))
                .ToList();
            var members = communities[i]
                .Select(id => WithRelationProvenance(entitiesById[id], internalRelations))
                .ToList();
            if (excerpts is not null &&
                !members.SelectMany(GraphProvenance.SourceChunkIds).Any(excerpts.ContainsKey))
            {
                continue; // not reached by the chunks just ingested
            }
            if (GraphProvenance.CarriesTenant(members) &&
                GraphProvenance.DeriveMetadata(members, "community", "GraphSummary", "graph-rag", "community").TenantId is null)
            {
                continue; // tenants share it: unknown owner, withheld (never prompted)
            }
            List<DocumentChunk> sources = excerpts is null
                ? []
                : [.. members.SelectMany(GraphProvenance.SourceChunkIds)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .Select(id => excerpts.GetValueOrDefault(id))
                    .OfType<DocumentChunk>()];

            var prompt = BuildPrompt(members, internalRelations, sources, entitiesById);
            var response = await _chat.GetResponseAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
            summaries.Add(new CommunitySummary(
                CommunityId: tenantId is null ? $"community-{i}" : $"{tenantId}/community-{i}",
                Members: members,
                Summary: (response.Text ?? string.Empty).Trim())
            {
                Relations = internalRelations,
            });
        }
        return summaries;
    }

    // The edge is a fact read from its source chunks and shown in the community
    // prompt, so both endpoints count those chunks as sources: the community label
    // then covers them even when such a chunk names no entity of its own
    // (fail-closed). Only the per-source keys are copied; the entity's own
    // aggregate keys stay as stored.
    private static GraphEntity WithRelationProvenance(GraphEntity entity, List<GraphRelation> relations)
    {
        Dictionary<string, string>? merged = null;
        foreach (var r in relations)
        {
            if (!string.Equals(r.FromId, entity.Id, StringComparison.Ordinal) &&
                !string.Equals(r.ToId, entity.Id, StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var (key, value) in GraphProvenance.OrEmpty(r.Properties))
            {
                if (key.StartsWith(GraphProvenance.SourceKeyPrefix, StringComparison.Ordinal))
                {
                    merged ??= new Dictionary<string, string>(GraphProvenance.OrEmpty(entity.Properties), StringComparer.Ordinal);
                    merged.TryAdd(key, value);
                }
            }
        }
        return merged is null ? entity : entity with { Properties = merged };
    }

    // Budget: members 40 %, relations 25 %, excerpts the rest. Each section stops
    // at its share and says how many lines it left out; the final prompt is
    // guaranteed to be at most MaxPromptChars.
    private string BuildPrompt(
        IReadOnlyList<GraphEntity> members,
        IReadOnlyList<GraphRelation> relations,
        IReadOnlyList<DocumentChunk> sources,
        Dictionary<string, GraphEntity> entitiesById)
    {
        var budget = MaxPromptChars - Header.Length;
        var sb = new StringBuilder(Header, MaxPromptChars);

        string NameOf(string id) => entitiesById.TryGetValue(id, out var e) ? e.Name : id;

        AppendSection(sb, "Members:", members.Select(m =>
        {
            var props = GraphProvenance.OrEmpty(m.Properties)
                .Where(p => !GraphProvenance.IsProvenanceKey(p.Key))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}={p.Value}")
                .ToList();
            return $"- {m.Type}: {m.Name}" + (props.Count == 0 ? "" : " (" + string.Join("; ", props) + ")");
        }).ToList(), "members", budget * 40 / 100);

        AppendSection(sb, "Relations:",
            [.. relations.Select(r => $"- {NameOf(r.FromId)} -[{r.Type}]-> {NameOf(r.ToId)}")],
            "relations", budget * 25 / 100);

        AppendSection(sb, "Source excerpts:", [.. sources.Select(c =>
        {
            var text = c.Text.Length <= MaxExcerptChars ? c.Text : c.Text[..MaxExcerptChars] + "…";
            return $"- [{c.ChunkId}] {text.ReplaceLineEndings(" ")}";
        })], "excerpts", MaxPromptChars - sb.Length);

        return sb.Length <= MaxPromptChars ? sb.ToString() : sb.ToString(0, MaxPromptChars);
    }

    private static void AppendSection(StringBuilder sb, string title, List<string> lines, string noun, int share)
    {
        if (lines.Count == 0)
        {
            return;
        }
        const int OmissionReserve = 48;
        var start = sb.Length;
        sb.Append(title).Append('\n');
        var written = 0;
        foreach (var line in lines)
        {
            if (sb.Length - start + line.Length + 1 > share - OmissionReserve)
            {
                break;
            }
            sb.Append(line).Append('\n');
            written++;
        }
        if (written < lines.Count)
        {
            sb.Append("- (").Append(lines.Count - written).Append(" more ").Append(noun).Append(" not shown)\n");
        }
        sb.Append('\n');
    }
}
