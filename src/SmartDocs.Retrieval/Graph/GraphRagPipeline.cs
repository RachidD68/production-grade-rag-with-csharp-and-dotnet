using System.Text;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Microsoft GraphRAG 1.0-style indexer (the eager variant), in compact form.
/// At index time:
///   1. extract entities + relations per chunk (<see cref="EntityExtractor"/>,
///      one LLM call per chunk);
///   2. detect communities — connected components over the extracted edges,
///      a stand-in for Leiden, computed in memory (nothing is written to an
///      <see cref="IGraphStore"/>);
///   3. summarize each community via <see cref="IChatClient"/> from its
///      members, the relations between them and excerpts of the source chunks,
///      within a fixed prompt budget.
/// </summary>
/// <remarks>
/// <para>
/// At query time the consumer searches over the community summaries — see
/// <see cref="CommunitySummaryIndexer"/>, which upserts them into a vector
/// store. Members carry <see cref="GraphProvenance"/> from their source chunks
/// (a chunk that yields a relation counts as a source of both endpoints), so a
/// persisted summary inherits the most restrictive classification of every
/// chunk whose entities, relations or excerpts reached its prompt.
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

    private readonly EntityExtractor _extractor;
    private readonly IChatClient _chat;

    /// <summary>Create the pipeline.</summary>
    /// <param name="extractor">Per-chunk entity / relation extractor.</param>
    /// <param name="chat">The chat client that writes the community summaries.</param>
    /// <param name="maxPromptChars">
    /// Upper bound on the length of each community-summary prompt
    /// (default <see cref="DefaultMaxPromptChars"/>; minimum 1,000).
    /// </param>
    public GraphRagPipeline(EntityExtractor extractor, IChatClient chat, int maxPromptChars = DefaultMaxPromptChars)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPromptChars, 1_000);
        _extractor = extractor;
        _chat = chat;
        MaxPromptChars = maxPromptChars;
    }

    /// <summary>Upper bound on the length of each community-summary prompt, in characters.</summary>
    public int MaxPromptChars { get; }

    /// <summary>One community summary keyed by an arbitrary community id.</summary>
    /// <param name="CommunityId">Ordinal id, <c>community-{n}</c>.</param>
    /// <param name="Members">
    /// Every member entity (not only those that fit in the prompt), with
    /// <see cref="GraphProvenance"/> properties from its source chunks.
    /// </param>
    /// <param name="Summary">The model's summary.</param>
    public sealed record CommunitySummary(string CommunityId, IReadOnlyList<GraphEntity> Members, string Summary)
    {
        /// <summary>Relations whose both endpoints are members of the community.</summary>
        public IReadOnlyList<GraphRelation> Relations { get; init; } = [];
    }

    /// <summary>Extract, cluster and summarize <paramref name="chunks"/>.</summary>
    public async Task<IReadOnlyList<CommunitySummary>> IndexAsync(
        IEnumerable<DocumentChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        // 1. Extract.
        var entitiesById = new Dictionary<string, GraphEntity>(StringComparer.OrdinalIgnoreCase);
        var sourcesById = new Dictionary<string, List<DocumentChunk>>(StringComparer.OrdinalIgnoreCase);
        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var relations = new List<GraphRelation>();
        var seenRelations = new HashSet<(string, string, string)>();
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ext = await _extractor.ExtractAsync(chunk.Text, cancellationToken).ConfigureAwait(false);
            foreach (var e in ext.Entities)
            {
                if (string.IsNullOrEmpty(e.Id))
                {
                    continue;
                }
                entitiesById[e.Id] = e;
                AddSource(sourcesById, e.Id, chunk);
                if (!adjacency.ContainsKey(e.Id))
                {
                    adjacency[e.Id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
            }
            foreach (var r in ext.Relations)
            {
                if (string.IsNullOrEmpty(r.FromId) || string.IsNullOrEmpty(r.ToId))
                {
                    continue;
                }
                if (seenRelations.Add((r.FromId.ToUpperInvariant(), r.ToId.ToUpperInvariant(), r.Type ?? string.Empty)))
                {
                    relations.Add(r);
                }
                AddEdge(adjacency, r.FromId, r.ToId);
                AddEdge(adjacency, r.ToId, r.FromId);
                // The edge is a fact read from this chunk and is shown in the
                // community prompt, so both endpoints count it as a source: the
                // community label then covers it even when the chunk names no
                // entity of its own (fail-closed).
                AddSource(sourcesById, r.FromId, chunk);
                AddSource(sourcesById, r.ToId, chunk);
            }
        }

        // 2. Communities = connected components (stand-in for Leiden).
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var communities = new List<List<string>>();
        foreach (var node in adjacency.Keys)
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
                if (adjacency.TryGetValue(cur, out var nbrs))
                {
                    foreach (var n in nbrs)
                    {
                        stack.Push(n);
                    }
                }
            }
            communities.Add(component);
        }

        // 3. Summarize each community from grounded, size-capped input.
        var summaries = new List<CommunitySummary>();
        for (int i = 0; i < communities.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var memberIds = new HashSet<string>(communities[i].Where(entitiesById.ContainsKey), StringComparer.OrdinalIgnoreCase);
            if (memberIds.Count == 0)
            {
                continue;
            }
            var members = communities[i].Where(memberIds.Contains)
                .Select(id => entitiesById[id] with
                {
                    Properties = GraphProvenance.Stamp(entitiesById[id].Properties, sourcesById[id]),
                })
                .ToList();
            var internalRelations = relations
                .Where(r => memberIds.Contains(r.FromId) && memberIds.Contains(r.ToId))
                .ToList();
            var sources = memberIds.SelectMany(id => sourcesById[id])
                .DistinctBy(c => c.ChunkId, StringComparer.Ordinal)
                .OrderBy(c => c.ChunkId, StringComparer.Ordinal)
                .ToList();

            var prompt = BuildPrompt(members, internalRelations, sources, entitiesById);
            var response = await _chat.GetResponseAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
            summaries.Add(new CommunitySummary(
                CommunityId: $"community-{i}",
                Members: members,
                Summary: (response.Text ?? string.Empty).Trim())
            {
                Relations = internalRelations,
            });
        }
        return summaries;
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

    private static void AddSource(Dictionary<string, List<DocumentChunk>> sourcesById, string id, DocumentChunk chunk)
    {
        if (!sourcesById.TryGetValue(id, out var list))
        {
            list = [];
            sourcesById[id] = list;
        }
        if (!list.Exists(c => string.Equals(c.ChunkId, chunk.ChunkId, StringComparison.Ordinal)))
        {
            list.Add(chunk);
        }
    }

    private static void AddEdge(Dictionary<string, HashSet<string>> adjacency, string from, string to)
    {
        if (!adjacency.TryGetValue(from, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            adjacency[from] = set;
        }
        set.Add(to);
    }
}
