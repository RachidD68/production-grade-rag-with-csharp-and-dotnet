using System.Globalization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Retrieval.Graph;

/// <summary>
/// Source provenance for graph entities and relations, and the rules that turn
/// it back into the <see cref="DocumentMetadata"/> of a synthetic graph result.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="GraphEntity"/> has no classification of its own: an entity is
/// whatever the extractor read out of one or more source chunks. So that a
/// summary built from graph content can be authorized like the chunks it came
/// from, <see cref="DocumentToGraphPipeline"/> stamps the reserved
/// <c>sd_*</c> properties below onto every entity and relation, taken from the
/// chunks that produced them. They travel through the ordinary property map,
/// so any <see cref="IGraphStore"/> adapter that round-trips properties (the
/// Neo4j adapter does) keeps them without a schema change.
/// </para>
/// <para>
/// The rule is fail-closed: an entity seen in several chunks takes the MOST
/// restrictive confidentiality level among them, and an entity with no (or an
/// unrecognized) level is treated as <c>Confidential</c>. Office and silo are
/// kept only when every source agrees; otherwise they become
/// <see cref="MixedScope"/>, which no office- or silo-scoped filter matches.
/// </para>
/// <para>
/// Provenance is monotonic across ingest runs. Besides the aggregate keys of
/// the latest write, <see cref="Stamp"/> writes one
/// <c>sd_src:{chunkId}</c> key per source chunk. A store that merges properties
/// additively (Neo4j's <c>SET e += $props</c>) keeps the facts of an earlier
/// run AND that run's per-source keys, while a later run overwrites the
/// aggregate keys; <see cref="DeriveMetadata"/> and
/// <see cref="SourceChunkIds"/> therefore read the union of both, so a later
/// Public ingest can never relabel facts that came from a Restricted chunk. A
/// store that replaces the property map on upsert drops the old facts together
/// with their per-source keys, which is equally safe. The flip side: a label
/// never goes down by re-ingesting; removing a source requires rebuilding the
/// entity (or the graph).
/// </para>
/// </remarks>
public static class GraphProvenance
{
    /// <summary>Prefix shared by every reserved provenance property key.</summary>
    public const string KeyPrefix = "sd_";

    /// <summary>Most restrictive <c>ConfidentialityLevel</c> among the sources.</summary>
    public const string ConfidentialityKey = "sd_confidentiality";

    /// <summary>The office of the sources, or <see cref="MixedScope"/> when they disagree.</summary>
    public const string OfficeKey = "sd_office";

    /// <summary>The silo of the sources, or <see cref="MixedScope"/> when they disagree.</summary>
    public const string SiloKey = "sd_silo";

    /// <summary>Latest fiscal year among the sources.</summary>
    public const string FiscalYearKey = "sd_fiscalYear";

    /// <summary>Latest <c>LastModified</c> among the sources (ISO <c>yyyy-MM-dd</c>).</summary>
    public const string LastModifiedKey = "sd_lastModified";

    /// <summary>Ordinal-sorted, <c>|</c>-separated source chunk ids.</summary>
    public const string SourceChunksKey = "sd_sourceChunkIds";

    /// <summary>
    /// Prefix of the per-source keys (<c>sd_src:{chunkId}</c>), whose value is
    /// <c>level|office|silo|fiscalYear|yyyy-MM-dd</c> for that one chunk. These
    /// keys survive an additive property merge, which is what keeps the label
    /// monotonic across ingest runs.
    /// </summary>
    public const string SourceKeyPrefix = "sd_src:";

    /// <summary>Scope value used when sources disagree, or when there is no source at all.</summary>
    public const string MixedScope = "Mixed";

    /// <summary>The level assumed when a source carries no recognized classification.</summary>
    public const string MostRestrictiveLevel = "Confidential";

    // Same ordering as SecurityContext (Core.Authorization): Public < Internal < Restricted < Confidential.
    private static readonly string[] Levels = ["Public", "Internal", "Restricted", MostRestrictiveLevel];

    private const char ListSeparator = '|';

    /// <summary>Whether <paramref name="key"/> is a reserved provenance key (never trusted from the extractor).</summary>
    public static bool IsProvenanceKey(string key) =>
        key is not null && key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The most restrictive of <paramref name="levels"/>. An empty sequence, a
    /// missing value or an unknown value yields <see cref="MostRestrictiveLevel"/>.
    /// </summary>
    public static string MostRestrictive(IEnumerable<string?> levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        var max = -1;
        foreach (var level in levels)
        {
            var idx = level is null ? -1 : Array.IndexOf(Levels, level);
            if (idx < 0)
            {
                return MostRestrictiveLevel;
            }
            max = Math.Max(max, idx);
        }
        return max < 0 ? MostRestrictiveLevel : Levels[max];
    }

    /// <summary>
    /// Copy <paramref name="properties"/> without any extractor-supplied
    /// <c>sd_*</c> key and add provenance computed from <paramref name="sources"/>.
    /// </summary>
    /// <param name="properties">The extracted properties; <see langword="null"/> is treated as empty.</param>
    /// <param name="sources">The chunks the entity or relation was extracted from.</param>
    public static IReadOnlyDictionary<string, string> Stamp(
        IReadOnlyDictionary<string, string>? properties,
        IReadOnlyCollection<DocumentChunk> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in OrEmpty(properties))
        {
            if (!IsProvenanceKey(key))
            {
                result[key] = value;
            }
        }

        var metas = sources.Select(s => s.Metadata).ToList();
        result[ConfidentialityKey] = MostRestrictive(metas.Select(m => (string?)m.ConfidentialityLevel));
        result[OfficeKey] = Agreed(metas.Select(m => m.Office));
        result[SiloKey] = Agreed(metas.Select(m => m.Silo));
        result[FiscalYearKey] = (metas.Count == 0 ? 0 : metas.Max(m => m.FiscalYear))
            .ToString(CultureInfo.InvariantCulture);
        result[LastModifiedKey] = (metas.Count == 0 ? DateOnly.MinValue : metas.Max(m => m.LastModified))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        result[SourceChunksKey] = string.Join(ListSeparator,
            sources.Select(s => s.ChunkId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        foreach (var source in sources)
        {
            var m = source.Metadata;
            result[SourceKeyPrefix + source.ChunkId] = string.Join(ListSeparator,
                m.ConfidentialityLevel, m.Office, m.Silo,
                m.FiscalYear.ToString(CultureInfo.InvariantCulture),
                m.LastModified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        return result;
    }

    /// <summary>
    /// The source chunk ids recorded on <paramref name="entity"/> — the union of
    /// <see cref="SourceChunksKey"/> and every <see cref="SourceKeyPrefix"/> key,
    /// ordinal-sorted (empty when none).
    /// </summary>
    public static IReadOnlyList<string> SourceChunkIds(GraphEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var props = OrEmpty(entity.Properties);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        if (props.TryGetValue(SourceChunksKey, out var raw) && !string.IsNullOrEmpty(raw))
        {
            ids.UnionWith(raw.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries));
        }
        foreach (var key in props.Keys)
        {
            if (key.StartsWith(SourceKeyPrefix, StringComparison.Ordinal) && key.Length > SourceKeyPrefix.Length)
            {
                ids.Add(key[SourceKeyPrefix.Length..]);
            }
        }
        return [.. ids];
    }

    /// <summary>
    /// Metadata for a synthetic result built from <paramref name="entities"/>:
    /// most restrictive confidentiality, agreed office / silo (else
    /// <see cref="MixedScope"/>), latest fiscal year and last-modified date,
    /// taken over every provenance record of every entity (the aggregate keys
    /// of the latest write and all per-source keys accumulated across runs).
    /// </summary>
    /// <param name="entities">The entities the result was built from.</param>
    /// <param name="id">The synthetic document id.</param>
    /// <param name="documentType">E.g. <c>GraphSummary</c> or <c>GraphNode</c>.</param>
    /// <param name="author">The producing component, e.g. <c>lazy-graph-rag</c>.</param>
    /// <param name="title">A human-readable title.</param>
    public static DocumentMetadata DeriveMetadata(
        IReadOnlyCollection<GraphEntity> entities,
        string id,
        string documentType,
        string author,
        string title)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var records = entities.SelectMany(Records).ToList();

        var fiscalYear = records
            .Select(r => int.TryParse(r.FiscalYear, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : 0)
            .DefaultIfEmpty(0).Max();
        var lastModified = records
            .Select(r => DateOnly.TryParseExact(r.LastModified, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d) ? d : DateOnly.MinValue)
            .DefaultIfEmpty(DateOnly.MinValue).Max();

        return new DocumentMetadata(
            Id: id,
            Silo: Agreed(records.Select(r => r.Silo)),
            Department: "Graph",
            Office: Agreed(records.Select(r => r.Office)),
            ConfidentialityLevel: MostRestrictive(records.Select(r => r.Level)),
            DocumentType: documentType,
            FiscalYear: fiscalYear,
            Author: author,
            LastModified: lastModified,
            Title: title);
    }

    /// <summary>
    /// <paramref name="properties"/>, or an empty map when it is <see langword="null"/>
    /// (structured-output extraction leaves <c>Properties</c> unset when the
    /// model omits the key, despite the non-nullable annotation).
    /// </summary>
    internal static IReadOnlyDictionary<string, string> OrEmpty(IReadOnlyDictionary<string, string>? properties) =>
        properties ?? EmptyProperties;

    private static readonly IReadOnlyDictionary<string, string> EmptyProperties =
        new Dictionary<string, string>(StringComparer.Ordinal);

    // One provenance record per aggregate block and per sd_src:* key. An entity
    // with neither yields a single all-null record, which MostRestrictive maps
    // to Confidential and Agreed maps to MixedScope (fail-closed). A per-source
    // value that does not parse also yields nulls, for the same reason.
    private static IEnumerable<ProvenanceRecord> Records(GraphEntity entity)
    {
        var props = OrEmpty(entity.Properties);
        string? Get(string key) => props.TryGetValue(key, out var v) ? v : null;

        var any = false;
        if (props.ContainsKey(ConfidentialityKey))
        {
            any = true;
            yield return new ProvenanceRecord(Get(ConfidentialityKey), Get(OfficeKey), Get(SiloKey),
                Get(FiscalYearKey), Get(LastModifiedKey));
        }
        foreach (var (key, value) in props)
        {
            if (!key.StartsWith(SourceKeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            any = true;
            var parts = (value ?? string.Empty).Split(ListSeparator);
            yield return parts.Length == 5
                ? new ProvenanceRecord(parts[0], parts[1], parts[2], parts[3], parts[4])
                : new ProvenanceRecord(null, null, null, null, null);
        }
        if (!any)
        {
            yield return new ProvenanceRecord(null, null, null, null, null);
        }
    }

    private readonly record struct ProvenanceRecord(
        string? Level, string? Office, string? Silo, string? FiscalYear, string? LastModified);

    // The single value every source agrees on; MixedScope when they differ,
    // when one is missing, or when there are no sources.
    private static string Agreed(IEnumerable<string?> values)
    {
        string? agreed = null;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value) || (agreed is not null && !string.Equals(agreed, value, StringComparison.Ordinal)))
            {
                return MixedScope;
            }
            agreed = value;
        }
        return agreed ?? MixedScope;
    }
}
