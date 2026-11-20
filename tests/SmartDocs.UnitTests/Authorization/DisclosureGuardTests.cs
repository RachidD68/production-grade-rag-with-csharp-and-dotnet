using System.Diagnostics.Metrics;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// The full <see cref="DisclosureGuard"/>: entitlement re-read with a TTL, metadata
/// classification, one batched ownership lookup through <see cref="TenantGuard"/>,
/// and the published-version check.
/// </summary>
[Collection(AuthorizationMeterGroup.Name)]
public sealed class DisclosureGuardTests
{
    [Fact]
    public async Task Published_rows_of_the_callers_tenant_are_permitted_unchanged()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "Remote work is allowed.", Axis(0));

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(chunk)]);

        Assert.Same(chunk, Assert.Single(result.Permitted).Chunk);
        Assert.Empty(result.Denied);
        Assert.Same(ctx, result.EffectiveContext);
        Assert.False(result.EntitlementsChanged);
    }

    [Fact]
    public async Task Unknown_subject_is_denied_everything_as_SubjectDisabled()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));
        var stranger = ctx with { SubjectId = "mallory" };

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, stranger, [Hit(chunk)]);

        Assert.Empty(result.Permitted);
        Assert.Equal(DenialReason.SubjectDisabled, Assert.Single(result.Denied).Reason);
        Assert.True(result.EntitlementsChanged);
    }

    [Fact]
    public async Task Disabled_subject_is_denied_before_the_context_is_rebuilt()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));
        world.Entitlements.Disable("tenant-a", "alice");

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(chunk)]);

        Assert.Empty(result.Permitted);
        Assert.Equal(DenialReason.SubjectDisabled, Assert.Single(result.Denied).Reason);
        Assert.True(result.EntitlementsChanged);
        // WithEntitlements ignores Disabled, so the guard must not hand back a rebuilt context that looks usable.
        Assert.Same(ctx, result.EffectiveContext);
    }

    [Fact]
    public async Task Metadata_denials_carry_their_reason()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice", "Internal", "hr");
        var ok = await world.PublishAsync("tenant-a", "doc-ok", "ok", Axis(0));
        var secret = await world.PublishAsync("tenant-a", "doc-secret", "secret", Axis(0), level: "Confidential");
        var finance = await world.PublishAsync("tenant-a", "doc-fin", "finance", Axis(0), group: "finance");
        var other = await world.PublishAsync("tenant-b", "doc-1", "other tenant", Axis(0));

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx,
            [Hit(ok), Hit(secret), Hit(finance), Hit(other)]);

        Assert.Same(ok, Assert.Single(result.Permitted).Chunk);
        Assert.Equal(
            [DenialReason.ClearanceExceeded, DenialReason.GroupNotGranted, DenialReason.WrongTenant],
            result.Denied.Select(d => d.Reason));
        Assert.Equal("doc-1", result.Denied[2].Evidence.DocumentId);
        Assert.Equal("tenant-b", result.Denied[2].Evidence.TenantId);
    }

    [Fact]
    public async Task A_row_whose_payload_claims_the_callers_tenant_but_the_registry_does_not_is_WrongTenant_with_an_incident()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "tenant b's text", Axis(0));
        // A forged / mis-written payload: tenant-b's row stamped as tenant-a, keeping tenant-b's storage key in the registry.
        var forged = theirs with { Metadata = theirs.Metadata with { TenantId = "tenant-a" } };
        await world.Registry.RecordPreparedAsync(
            new DocumentKey(AuthorizationWorld.Generation, "tenant-b", "doc-x"),
            new RevisionEntry(
                new DocumentRevision("tenant-b", "doc-x", 1, "v", "sha", "u", new ParserIdentity("p", "1"), null, "Internal", DateTimeOffset.UnixEpoch),
                PublicationState.Prepared,
                [new ChunkManifestEntry(forged.ChunkId, forged.StorageKey, "sha", new EvidenceLocator(0, 1))],
                DateTimeOffset.UnixEpoch),
            0);

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(forged)]);

        Assert.Empty(result.Permitted);
        Assert.Equal(DenialReason.WrongTenant, Assert.Single(result.Denied).Reason);
        Assert.Equal("tenant-leak-prevented", Assert.Single(world.Alerts.Incidents).Kind);
    }

    [Fact]
    public async Task A_row_the_registry_does_not_know_is_UnknownOwnership()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var stray = ContractChunk("tenant-a", "doc-stray", "v1");

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(stray)]);

        Assert.Equal(DenialReason.UnknownOwnership, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task Without_RequireOwnershipIndex_an_unknown_owner_falls_through_to_the_version_check()
    {
        var world = new AuthorizationWorld(requireOwnership: false);
        var ctx = world.Grant("tenant-a", "alice");
        var stray = ContractChunk("tenant-a", "doc-stray", "v1");

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(stray)]);

        Assert.Equal(DenialReason.UnpublishedVersion, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task A_prepared_but_unpublished_row_is_UnpublishedVersion()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var prepared = await world.PrepareAsync("tenant-a", "doc-1", "draft", Axis(0));

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(prepared)]);

        Assert.Equal(DenialReason.UnpublishedVersion, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task A_superseded_row_is_UnpublishedVersion_once_the_new_version_is_published()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var v1 = await world.PublishAsync("tenant-a", "doc-1", "old policy", Axis(0));
        var v2 = await world.PublishAsync("tenant-a", "doc-1", "new policy", Axis(1));

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(v1), Hit(v2)]);

        Assert.Same(v2, Assert.Single(result.Permitted).Chunk);
        Assert.Equal(DenialReason.UnpublishedVersion, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task Ownership_and_versions_are_read_in_one_batched_call_per_page()
    {
        var registry = new CountingRegistry();
        var entitlements = new InMemoryEntitlementSource();
        var sink = new CapturingAlertSink();
        var guard = new DisclosureGuard(entitlements, registry, new TenantGuard(sink), sink);
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        entitlements.Set("tenant-a", "alice", new Entitlements(ctx.Security, ctx.Groups));
        var hits = new List<RetrievalResult>();
        for (var i = 0; i < 5; i++)
        {
            hits.Add(Hit(await world.PublishAsync("tenant-a", $"doc-{i}", $"text {i}", Axis(0))));
        }
        registry.Inner = world.Registry;

        var result = await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, hits);

        Assert.Equal(5, result.Permitted.Count);
        Assert.Equal(1, registry.OwnerCalls);
        Assert.Equal(1, registry.VersionCalls);
    }

    [Fact]
    public async Task A_changed_policy_version_yields_the_effective_context_and_EntitlementsChanged()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice", "Internal", "hr", "finance");
        var finance = await world.PublishAsync("tenant-a", "doc-fin", "budget", Axis(0), group: "finance");
        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.ExternalReranker, ctx, [Hit(finance)]);

        Assert.Empty(result.Permitted);
        Assert.Equal(DenialReason.GroupNotGranted, Assert.Single(result.Denied).Reason);
        Assert.True(result.EntitlementsChanged);
        Assert.NotEqual(ctx.AclPolicyVersion, result.EffectiveContext.AclPolicyVersion);
        Assert.Equal(ctx.RequestId, result.EffectiveContext.RequestId);
        Assert.Equal(ctx.IndexGeneration, result.EffectiveContext.IndexGeneration);
    }

    [Fact]
    public async Task Entitlements_are_cached_for_at_most_the_TTL()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var world = new AuthorizationWorld(TimeSpan.FromSeconds(30), time);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var finance = await world.PublishAsync("tenant-a", "doc-fin", "budget", Axis(0), group: "finance");

        Assert.Single((await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(finance)])).Permitted);
        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        time.Advance(TimeSpan.FromSeconds(29));
        var inside = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(finance)]);
        time.Advance(TimeSpan.FromSeconds(2));
        var after = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(finance)]);

        Assert.Single(inside.Permitted);
        Assert.False(inside.EntitlementsChanged);
        Assert.Empty(after.Permitted);
        Assert.True(after.EntitlementsChanged);
    }

    [Fact]
    public async Task An_unknown_subject_granted_later_is_seen_without_waiting_for_the_TTL()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var world = new AuthorizationWorld(TimeSpan.FromSeconds(30), time);
        var ctx = world.Grant("tenant-a", "alice");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));
        var bob = ctx with { SubjectId = "bob", RequestId = "req-bob" };

        var before = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        world.Entitlements.Set("tenant-a", "bob", new Entitlements(ctx.Security, ctx.Groups));
        var after = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);

        Assert.Equal(DenialReason.SubjectDisabled, Assert.Single(before.Denied).Reason);
        Assert.Same(chunk, Assert.Single(after.Permitted).Chunk);
    }

    [Fact]
    public async Task The_entitlement_cache_never_holds_more_subjects_than_its_size_limit()
    {
        var world = new AuthorizationWorld();
        var counting = new CountingEntitlementSource(world.Entitlements);
        var sink = new CapturingAlertSink();
        var guard = new DisclosureGuard(counting, world.Registry, new TenantGuard(sink), sink,
            new DisclosureGuardOptions { EntitlementCacheTtl = TimeSpan.FromMinutes(5), EntitlementCacheSizeLimit = 1 },
            new MutableTimeProvider(DateTimeOffset.UnixEpoch));
        var alice = world.Grant("tenant-a", "alice");
        var bob = world.Grant("tenant-a", "bob");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));

        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, alice, [Hit(chunk)]);
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, alice, [Hit(chunk)]);
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);

        // alice fills the only slot and is read once; bob does not fit, so every call reads the source.
        Assert.Equal(1, counting.Reads("tenant-a", "alice"));
        Assert.Equal(2, counting.Reads("tenant-a", "bob"));
    }

    [Fact]
    public async Task A_full_entitlement_cache_admits_a_new_subject_once_the_oldest_entry_expires()
    {
        var world = new AuthorizationWorld();
        var counting = new CountingEntitlementSource(world.Entitlements);
        var sink = new CapturingAlertSink();
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var guard = new DisclosureGuard(counting, world.Registry, new TenantGuard(sink), sink,
            new DisclosureGuardOptions { EntitlementCacheTtl = TimeSpan.FromMinutes(5), EntitlementCacheSizeLimit = 1 },
            time);
        var alice = world.Grant("tenant-a", "alice");
        var bob = world.Grant("tenant-a", "bob");
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));

        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, alice, [Hit(chunk)]);
        time.Advance(TimeSpan.FromMinutes(4));
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        Assert.Equal(2, counting.Reads("tenant-a", "bob"));     // full, alice not expired: bob is not cached

        time.Advance(TimeSpan.FromMinutes(1));                   // alice's entry expires now
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, bob, [Hit(chunk)]);
        Assert.Equal(3, counting.Reads("tenant-a", "bob"));     // the sweep made room: bob is cached

        await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, alice, [Hit(chunk)]);
        Assert.Equal(2, counting.Reads("tenant-a", "alice"));   // alice was swept and is read again
    }

    [Fact]
    public void Without_a_registry_and_RequireOwnershipIndex_the_guard_refuses_to_build()
    {
        var sink = new CapturingAlertSink();
        Assert.Throws<ArgumentException>(() =>
            new DisclosureGuard(new InMemoryEntitlementSource(), registry: null, new TenantGuard(sink), sink));

        var offline = new DisclosureGuard(new InMemoryEntitlementSource(), registry: null, new TenantGuard(sink), sink,
            new DisclosureGuardOptions { RequireOwnershipIndex = false });
        Assert.NotNull(offline);
    }

    [Fact]
    public async Task Without_a_registry_only_entitlements_and_metadata_are_checked()
    {
        var sink = new CapturingAlertSink();
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var guard = new DisclosureGuard(world.Entitlements, registry: null, new TenantGuard(sink), sink,
            new DisclosureGuardOptions { RequireOwnershipIndex = false });
        var stray = ContractChunk("tenant-a", "doc-stray", "v1");
        var other = ContractChunk("tenant-b", "doc-stray", "v1");

        var result = await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(stray), Hit(other)]);

        Assert.Same(stray, Assert.Single(result.Permitted).Chunk);
        Assert.Equal(DenialReason.WrongTenant, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task Every_denial_increments_the_denied_counter_by_boundary_and_reason()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var other = await world.PublishAsync("tenant-b", "doc-1", "other", Axis(0));
        var recorded = new List<(long Value, string? Boundary, string? Reason)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DisclosureGuard.MeterName && instrument.Name == "smartdocs.authz.denied")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? boundary = null, reason = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "boundary")
                {
                    boundary = tag.Value as string;
                }
                if (tag.Key == "reason")
                {
                    reason = tag.Value as string;
                }
            }
            if (boundary == nameof(DisclosureBoundary.McpTool))
            {
                lock (recorded)
                {
                    recorded.Add((value, boundary, reason));
                }
            }
        });
        listener.Start();

        await world.Guard.AuthorizeAsync(DisclosureBoundary.McpTool, ctx, [Hit(other)]);

        var measurement = Assert.Single(recorded);
        Assert.Equal((1L, "McpTool", "WrongTenant"), measurement);
    }

    private static DocumentChunk ContractChunk(string tenant, string documentId, string version)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "a",
            new DateOnly(2026, 1, 1), "t")
        { TenantId = tenant, DocumentVersion = version };
        return new DocumentChunk($"{documentId}#0", documentId, 0, "stray text", 0, 10, metadata);
    }

    private sealed class CountingEntitlementSource(IEntitlementSource inner) : IEntitlementSource
    {
        private readonly Dictionary<(string, string), int> _reads = [];

        public int Reads(string tenantId, string subjectId)
        {
            lock (_reads)
            {
                return _reads.GetValueOrDefault((tenantId, subjectId));
            }
        }

        public ValueTask<Entitlements?> GetAsync(string tenantId, string subjectId, CancellationToken cancellationToken = default)
        {
            lock (_reads)
            {
                _reads[(tenantId, subjectId)] = _reads.GetValueOrDefault((tenantId, subjectId)) + 1;
            }
            return inner.GetAsync(tenantId, subjectId, cancellationToken);
        }
    }

    private sealed class CountingRegistry : IDocumentRegistryReader
    {
        public InMemoryDocumentRegistry Inner { get; set; } = new();

        public int OwnerCalls { get; private set; }

        public int VersionCalls { get; private set; }

        public RegistryDurability Durability => Inner.Durability;

        public Task<DocumentRecord?> GetAsync(DocumentKey key, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The guard must not read records one by one.");

        public Task<IReadOnlyDictionary<DocumentKey, string?>> GetPublishedVersionsAsync(
            IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken = default)
        {
            VersionCalls++;
            return Inner.GetPublishedVersionsAsync(keys, cancellationToken);
        }

        public Task<IReadOnlyDictionary<StorageKey, string?>> GetOwnersAsync(
            string indexGeneration, IReadOnlyCollection<StorageKey> keys, CancellationToken cancellationToken = default)
        {
            OwnerCalls++;
            return Inner.GetOwnersAsync(indexGeneration, keys, cancellationToken);
        }

        public IAsyncEnumerable<DocumentRecord> ListAsync(string indexGeneration, string? tenantId = null, CancellationToken cancellationToken = default) =>
            Inner.ListAsync(indexGeneration, tenantId, cancellationToken);
    }
}
