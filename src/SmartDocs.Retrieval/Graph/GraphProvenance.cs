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

    /// <summary>Scope value used when sources disagree, or when there is no source at all.</summary>
    public const string MixedScope = "Mixed";

    /// <summary>The level assumed when a source carries no recognized classification.</summary>
    public const string MostRestrictiveLevel = "Confidential";

    // Same ordering as SecurityContext (Routing): Public < Internal < Restricted < Confidential.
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
        return result;
    }

    /// <summary>The source chunk ids recorded on <paramref name="entity"/> (empty when none).</summary>
    public static IReadOnlyList<string> SourceChunkIds(GraphEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return OrEmpty(entity.Properties).TryGetValue(SourceChunksKey, out var raw) && !string.IsNullOrEmpty(raw)
            ? raw.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    /// <summary>
    /// Metadata for a synthetic result built from <paramref name="entities"/>:
    /// most restrictive confidentiality, agreed office / silo (else
    /// <see cref="MixedScope"/>), latest fiscal year and last-modified date.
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
        static string? Get(GraphEntity e, string key) => OrEmpty(e.Properties).TryGetValue(key, out var v) ? v : null;

        var fiscalYear = entities
            .Select(e => int.TryParse(Get(e, FiscalYearKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : 0)
            .DefaultIfEmpty(0).Max();
        var lastModified = entities
            .Select(e => DateOnly.TryParseExact(Get(e, LastModifiedKey), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d) ? d : DateOnly.MinValue)
            .DefaultIfEmpty(DateOnly.MinValue).Max();

        return new DocumentMetadata(
            Id: id,
            Silo: Agreed(entities.Select(e => Get(e, SiloKey))),
            Department: "Graph",
            Office: Agreed(entities.Select(e => Get(e, OfficeKey))),
            ConfidentialityLevel: MostRestrictive(entities.Select(e => Get(e, ConfidentialityKey))),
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
