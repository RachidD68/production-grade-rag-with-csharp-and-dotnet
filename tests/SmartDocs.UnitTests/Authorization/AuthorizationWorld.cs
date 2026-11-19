using System.Collections.Immutable;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Registry;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// A small two-tenant world for the boundary tests: one in-memory store (the pinned
/// physical index of generation <see cref="Generation"/>), one in-memory document
/// registry that owns every published row, an entitlement source and the full
/// <see cref="DisclosureGuard"/>.
/// </summary>
internal sealed class AuthorizationWorld
{
    public const string Generation = "g-1";
    public const string PhysicalIndex = "smartdocs__g-1";

    private static readonly ParserIdentity Markdown = new("markdown-frontmatter", "2.0.0");
    private long _sequence;

    public AuthorizationWorld(TimeSpan? entitlementTtl = null, TimeProvider? time = null, bool requireOwnership = true)
    {
        Time = time ?? new MutableTimeProvider(new DateTimeOffset(2026, 11, 19, 9, 0, 0, TimeSpan.Zero));
        Guard = new DisclosureGuard(
            Entitlements,
            Registry,
            new TenantGuard(Alerts),
            Alerts,
            new DisclosureGuardOptions
            {
                EntitlementCacheTtl = entitlementTtl ?? TimeSpan.Zero,
                RequireOwnershipIndex = requireOwnership,
            },
            Time);
    }

    public InMemoryVectorStore Store { get; } = new(PhysicalIndex);

    public InMemoryDocumentRegistry Registry { get; } = new();

    public InMemoryEntitlementSource Entitlements { get; } = new();

    public CapturingAlertSink Alerts { get; } = new();

    public TimeProvider Time { get; }

    public DisclosureGuard Guard { get; }

    public AmbientRetrievalContextAccessor Accessor { get; } = new();

    /// <summary>Grant a subject and return a context built from the grant.</summary>
    public RetrievalContext Grant(string tenant, string subject, string clearance = "Internal", params string[] groups)
    {
        var entitlements = new Entitlements(new SecurityContext(clearance), groups.ToImmutableHashSet(StringComparer.Ordinal));
        Entitlements.Set(tenant, subject, entitlements);
        return new RetrievalContext
        {
            TenantId = tenant,
            SubjectId = subject,
            Security = entitlements.Security,
            Groups = entitlements.Groups,
            AclPolicyVersion = entitlements.PolicyVersion,
            IndexGeneration = Generation,
            PhysicalIndexName = PhysicalIndex,
            RequestId = "req-" + subject,
        };
    }

    /// <summary>Write one stamped row and record it Prepared (not published) in the registry.</summary>
    public async Task<DocumentChunk> PrepareAsync(
        string tenant, string documentId, string text, float[] vector, string level = "Internal", string? group = null)
    {
        var sha = ContentHash.Sha256Hex(text);
        var version = RevisionFingerprint.VersionOf(sha, Markdown, tenant, group, level);
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", level, "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + documentId)
        {
            TenantId = tenant,
            AccessGroup = group,
            DocumentVersion = version,
            IndexGeneration = Generation,
        };
        var chunk = new DocumentChunk($"{documentId}#0", documentId, 0, text, 0, text.Length, metadata);
        await Store.UpsertAsync([new EmbeddedChunk(chunk, vector, "test")]);

        var key = new DocumentKey(Generation, tenant, documentId);
        var record = await Registry.GetAsync(key);
        var revision = new DocumentRevision(tenant, documentId, ++_sequence, version, sha, $"data/{documentId}.md",
            Markdown, group, level, DateTimeOffset.UnixEpoch);
        var entry = new RevisionEntry(revision, PublicationState.Prepared,
            [new ChunkManifestEntry(chunk.ChunkId, chunk.StorageKey, sha, new EvidenceLocator(0, text.Length))],
            DateTimeOffset.UnixEpoch);
        var prepared = await Registry.RecordPreparedAsync(key, entry, record?.Revision ?? 0);
        Assert.True(prepared.Succeeded, prepared.Conflict);
        return chunk;
    }

    /// <summary>Write one stamped row and publish it.</summary>
    public async Task<DocumentChunk> PublishAsync(
        string tenant, string documentId, string text, float[] vector, string level = "Internal", string? group = null)
    {
        var chunk = await PrepareAsync(tenant, documentId, text, vector, level, group);
        await PublishPreparedAsync(chunk);
        return chunk;
    }

    /// <summary>Publish a row written with <see cref="PrepareAsync"/>.</summary>
    public async Task PublishPreparedAsync(DocumentChunk chunk)
    {
        var key = new DocumentKey(Generation, chunk.Metadata.TenantId!, chunk.DocumentId);
        var record = await Registry.GetAsync(key);
        var version = chunk.Metadata.DocumentVersion!;
        var validated = await Registry.SetStateAsync(key, version, PublicationState.Validated, record!.Revision);
        var published = await Registry.PublishAsync(key, version, validated.Revision);
        Assert.True(published.Succeeded, published.Conflict);
    }

    public static float[] Axis(int axis)
    {
        var v = new float[4];
        v[axis] = 1f;
        return v;
    }

    public static RetrievalResult Hit(DocumentChunk chunk, double score = 0.9) => new(chunk, score);
}

/// <summary>Captures every raised <see cref="SecurityIncident"/>.</summary>
internal sealed class CapturingAlertSink : ISecurityAlertSink
{
    private readonly List<SecurityIncident> _incidents = [];

    public IReadOnlyList<SecurityIncident> Incidents
    {
        get
        {
            lock (_incidents)
            {
                return [.. _incidents];
            }
        }
    }

    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        lock (_incidents)
        {
            _incidents.Add(incident);
        }
        return Task.CompletedTask;
    }
}

/// <summary>A store that returns a fixed list and records every search (topK and filter).</summary>
internal sealed class ScriptedVectorStore(params RetrievalResult[] rows) : IVectorStore
{
    public List<(int TopK, MetadataFilter? Filter)> Searches { get; } = [];

    public string CollectionName => "scripted";

    public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default)
    {
        Searches.Add((topK, filter));
        return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. rows.Take(topK)]);
    }

    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
