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
/// Tenancy follows the same rule. <see cref="TenantKey"/> (<c>sd_tenant</c>) records
/// the tenant of the sources, and <see cref="DeriveMetadata"/> sets
/// <see cref="DocumentMetadata.TenantId"/> only when every source agrees. A node that
/// two tenants both wrote facts about has an unknown owner, so a result built from
/// it is denied under every <c>RetrievalContext</c>: it is withheld, never shared.
/// </para>
/// <para>
/// Entity ids are namespaced by tenant (<see cref="EntityId"/>:
/// <c>{tenantId}/{entityId}</c>). When two tenants extract the same id (say
/// <c>acme</c>), each writes its own node (<c>tenant-a/acme</c>, <c>tenant-b/acme</c>),
/// so tenant B mentioning an entity can neither mix tenant A's node nor make it
/// disappear from A's results. A node that is mixed anyway (one written before ids
/// were namespaced, or by a writer that bypasses <see cref="DocumentToGraphPipeline"/>)
/// still fails closed: it is denied to both tenants. Known limitation:
/// <see cref="MixedScope"/> is a reserved value, so a real tenant whose id is the
/// literal <c>Mixed</c> is read as unknown ownership and denied.
/// </para>
/// <para>
/// Provenance is monotonic across ingest runs. Besides the aggregate keys of
/// the latest write, <see cref="Stamp"/> writes one
/// <c>sd_src:{tenantId}/{chunkId}</c> key per source chunk (tenant-qualified, because
/// chunk ids collide across tenants; a bare <c>sd_src:{chunkId}</c> for an unstamped
/// source). A store that merges properties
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

    /// <summary>
    /// The owning tenant of the sources (<see cref="DocumentMetadata.TenantId"/>), or
    /// <see cref="MixedScope"/> when they disagree or when only some carry one. Absent
    /// when no source carries a tenant (an unstamped, pre-tenancy source).
    /// </summary>
    public const string TenantKey = "sd_tenant";

    /// <summary>Ordinal-sorted, <c>|</c>-separated source chunk ids.</summary>
    public const string SourceChunksKey = "sd_sourceChunkIds";

    /// <summary>
    /// Prefix of the per-source keys (<c>sd_src:{tenantId}/{chunkId}</c>, or
    /// <c>sd_src:{chunkId}</c> for an unstamped source), whose value is
    /// <c>level|office|silo|fiscalYear|yyyy-MM-dd|tenant</c> for that one chunk (the
    /// tenant part is empty for an unstamped source; a five-part value written before
    /// tenants existed still parses, with an unknown tenant). These keys survive an
    /// additive property merge, which is what keeps the label and the tenant
    /// monotonic across ingest runs. The tenant qualifier matters because chunk ids collide
    /// across tenants: two tenants' sources with the same chunk id keep two records, so the
    /// node becomes mixed instead of changing owner.
    /// </summary>
    public const string SourceKeyPrefix = "sd_src:";

    /// <summary>Scope value used when sources disagree, or when there is no source at all.</summary>
    public const string MixedScope = "Mixed";

    /// <summary>The level assumed when a source carries no recognized classification.</summary>
    public const string MostRestrictiveLevel = "Confidential";

    // Same ordering as SecurityContext (Core.Authorization): Public < Internal < Restricted < Confidential.
    private static readonly string[] Levels = ["Public", "Internal", "Restricted", MostRestrictiveLevel];

    private const char ListSeparator = '|';

    private const char NamespaceSeparator = '/';

    /// <summary>
    /// The graph id of the entity <paramref name="entityId"/> extracted from a source of
    /// <paramref name="tenantId"/>: <c>{tenantId}/{entityId}</c>, or
    /// <paramref name="entityId"/> unchanged for an unstamped (pre-tenancy) source.
    /// </summary>
    /// <remarks>
    /// The extracted id is always prefixed, even when it already contains a <c>/</c>,
    /// so an extraction can never name a node in another tenant's namespace
    /// (<c>tenant-b/acme</c> read from tenant A's chunk becomes
    /// <c>tenant-a/tenant-b/acme</c>). That holds only because a tenant id never contains
    /// <c>/</c> (nor <c>|</c>, which splits the per-source records): such a tenant id is
    /// refused.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is empty or contains <c>/</c> or <c>|</c>.</exception>
    public static string EntityId(string? tenantId, string entityId)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        EnsureNamespaceSafeTenant(tenantId);
        return tenantId is null ? entityId : tenantId + "/" + entityId;
    }

    /// <summary>
    /// Refuses a tenant id the graph cannot namespace: an empty one, or one containing
    /// <c>/</c> (the separator of <c>{tenantId}/{entityId}</c> and of the per-source keys
    /// <c>sd_src:{tenantId}/{chunkId}</c>) or <c>|</c> (the separator of the per-source
    /// values, whose last part is the tenant). With either character, two different
    /// (tenant, id) pairs could produce the same node id (<c>a/b</c> + <c>x</c> and
    /// <c>a</c> + <c>b/x</c>), or a record could parse to another tenant.
    /// <see langword="null"/> (an unstamped, pre-tenancy source) is allowed.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is empty or contains <c>/</c> or <c>|</c>.</exception>
    internal static void EnsureNamespaceSafeTenant(string? tenantId, string paramName = "tenantId")
    {
        if (tenantId is null)
        {
            return;
        }
        if (tenantId.Length == 0 || tenantId.AsSpan().IndexOfAny(NamespaceSeparator, ListSeparator) >= 0)
        {
            throw new ArgumentException(
                $"Tenant id '{tenantId}' cannot namespace graph ids: it must be non-empty and contain neither " +
                $"'{NamespaceSeparator}' nor '{ListSeparator}'.",
                paramName);
        }
    }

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
    /// <exception cref="ArgumentException">A source's tenant id is empty or contains <c>/</c> or <c>|</c>.</exception>
    public static IReadOnlyDictionary<string, string> Stamp(
        IReadOnlyDictionary<string, string>? properties,
        IReadOnlyCollection<DocumentChunk> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        foreach (var source in sources)
        {
            EnsureNamespaceSafeTenant(source.Metadata.TenantId, nameof(sources));
        }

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
        if (metas.Any(m => m.TenantId is not null))
        {
            result[TenantKey] = Agreed(metas.Select(m => m.TenantId));
        }
        result[SourceChunksKey] = string.Join(ListSeparator,
            sources.Select(s => s.ChunkId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        foreach (var source in sources)
        {
            var m = source.Metadata;
            result[SourceKeyPrefix + SourceRef(m.TenantId, source.ChunkId)] = string.Join(ListSeparator,
                m.ConfidentialityLevel, m.Office, m.Silo,
                m.FiscalYear.ToString(CultureInfo.InvariantCulture),
                m.LastModified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                m.TenantId ?? string.Empty);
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
        return SourceChunkIdsOf(entity.Properties);
    }

    /// <summary>
    /// The owning tenant of <paramref name="entity"/>: the tenant every provenance
    /// record agrees on (the aggregate <see cref="TenantKey"/> of the latest write and
    /// every per-source record accumulated across runs), or <see langword="null"/>
    /// when the records disagree, when one has no tenant, or when there is no
    /// provenance at all. <see langword="null"/> is unknown ownership, which every
    /// <c>RetrievalContext</c> denies.
    /// </summary>
    public static string? TenantOf(GraphEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return TenantOf(Records(entity.Properties));
    }

    /// <summary>Same as <see cref="TenantOf(GraphEntity)"/>, for a relation's provenance.</summary>
    public static string? TenantOf(GraphRelation relation)
    {
        ArgumentNullException.ThrowIfNull(relation);
        return TenantOf(Records(relation.Properties));
    }

    internal static IReadOnlyList<string> SourceChunkIdsOf(IReadOnlyDictionary<string, string>? properties)
    {
        var props = OrEmpty(properties);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        if (props.TryGetValue(SourceChunksKey, out var raw) && !string.IsNullOrEmpty(raw))
        {
            ids.UnionWith(raw.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries));
        }
        foreach (var (key, value) in props)
        {
            if (key.StartsWith(SourceKeyPrefix, StringComparison.Ordinal) && key.Length > SourceKeyPrefix.Length)
            {
                ids.Add(ChunkIdOf(key[SourceKeyPrefix.Length..], value));
            }
        }
        return [.. ids];
    }

    // The per-source key is qualified by the source's tenant ({tenant}/{chunkId}): chunk ids
    // are {DocumentId}#{ChunkIndex} and collide across tenants, so an unqualified key would let
    // one tenant's write replace another tenant's record under an additive merge (and take
    // over the node). Stamp refuses a TenantId with '/' or '|', so the qualified form is unambiguous. An
    // unstamped source keeps the bare chunk id.
    private static string SourceRef(string? tenantId, string chunkId) =>
        tenantId is null ? chunkId : tenantId + "/" + chunkId;

    // The chunk id of a per-source key: the tenant qualifier (the value's tenant part) is
    // removed; a key written before tenant qualification is already a bare chunk id.
    private static string ChunkIdOf(string sourceRef, string? value)
    {
        var tenant = TenantPart(value);
        return tenant is not null
               && sourceRef.Length > tenant.Length + 1
               && sourceRef.StartsWith(tenant, StringComparison.Ordinal)
               && sourceRef[tenant.Length] == '/'
            ? sourceRef[(tenant.Length + 1)..]
            : sourceRef;
    }

    private static string? TenantPart(string? value)
    {
        var parts = (value ?? string.Empty).Split(ListSeparator, 6);
        return parts.Length == 6 && parts[5].Length > 0 ? parts[5] : null;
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
        var records = entities.SelectMany(e => Records(e.Properties)).ToList();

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
            Title: title)
        {
            // Only when every record names the same tenant; otherwise unknown ownership.
            TenantId = TenantOf(records),
        };
    }

    /// <summary>
    /// Whether any provenance record of <paramref name="entities"/> names a tenant
    /// (including <see cref="MixedScope"/>). Together with a <see langword="null"/>
    /// <see cref="DocumentMetadata.TenantId"/> from <see cref="DeriveMetadata"/>, this
    /// marks content that tenants share: it must be withheld, not summarized.
    /// Content with no tenant at all predates tenancy and is left to the caller.
    /// </summary>
    internal static bool CarriesTenant(IEnumerable<GraphEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        return entities.SelectMany(e => Records(e.Properties)).Any(r => r.Tenant is not null);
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
    private static IEnumerable<ProvenanceRecord> Records(IReadOnlyDictionary<string, string>? properties)
    {
        var props = OrEmpty(properties);
        string? Get(string key) => props.TryGetValue(key, out var v) ? v : null;

        var any = false;
        if (props.ContainsKey(ConfidentialityKey))
        {
            any = true;
            yield return new ProvenanceRecord(Get(ConfidentialityKey), Get(OfficeKey), Get(SiloKey),
                Get(FiscalYearKey), Get(LastModifiedKey), Get(TenantKey));
        }
        foreach (var (key, value) in props)
        {
            if (!key.StartsWith(SourceKeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }
            any = true;
            // The tenant is the last part and takes the rest of the value; a five-part
            // value predates tenancy and has an unknown tenant.
            var parts = (value ?? string.Empty).Split(ListSeparator, 6);
            yield return parts.Length switch
            {
                5 => new ProvenanceRecord(parts[0], parts[1], parts[2], parts[3], parts[4], null),
                6 => new ProvenanceRecord(parts[0], parts[1], parts[2], parts[3], parts[4],
                    parts[5].Length == 0 ? null : parts[5]),
                _ => new ProvenanceRecord(null, null, null, null, null, null),
            };
        }
        if (!any)
        {
            yield return new ProvenanceRecord(null, null, null, null, null, null);
        }
    }

    private readonly record struct ProvenanceRecord(
        string? Level, string? Office, string? Silo, string? FiscalYear, string? LastModified, string? Tenant);

    // The tenant every record agrees on; null (unknown) otherwise. MixedScope is never
    // a tenant, so a record already marked mixed denies the whole set.
    private static string? TenantOf(IEnumerable<ProvenanceRecord> records)
    {
        var tenant = Agreed(records.Select(r => r.Tenant));
        return string.Equals(tenant, MixedScope, StringComparison.Ordinal) ? null : tenant;
    }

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
