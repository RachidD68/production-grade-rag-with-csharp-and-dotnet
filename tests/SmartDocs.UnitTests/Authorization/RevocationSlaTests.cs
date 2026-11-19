using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking.Authorization;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// The revocation SLA: a revoked grant is denied at every boundary no later than
/// <see cref="DisclosureGuardOptions.EntitlementCacheTtl"/> after the source changes,
/// even for the same <see cref="RetrievalContext"/> instance. Both sides are asserted:
/// still served inside the TTL, denied after it.
/// </summary>
public sealed class RevocationSlaTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_revoked_grant_is_served_inside_the_TTL_and_denied_after_it_at_every_boundary()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var world = new AuthorizationWorld(Ttl, time);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "budget 2026", Axis(0), group: "finance");
        var store = new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard);
        var outbound = new RerankerBoundaryTests.RecordingExternalReranker();
        var reranker = new AuthorizingReranker(outbound, world.Accessor, world.Guard);

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        Assert.Single(await store.SearchAsync(Axis(0), 3));
        Assert.Single(await reranker.RerankAsync("q", [Hit(budget)], 1));

        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        time.Advance(Ttl - TimeSpan.FromSeconds(1));
        Assert.Single(await store.SearchAsync(Axis(0), 3));
        Assert.Single(await reranker.RerankAsync("q", [Hit(budget)], 1));

        time.Advance(TimeSpan.FromSeconds(2));
        var sentBefore = outbound.LastOrNull;
        Assert.Empty(await store.SearchAsync(Axis(0), 3));
        Assert.Empty(await reranker.RerankAsync("q", [Hit(budget)], 1));
        Assert.Same(sentBefore, outbound.LastOrNull);   // nothing left the process after the TTL

        var result = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)]);
        Assert.True(result.EntitlementsChanged);
        Assert.NotEqual(ctx.AclPolicyVersion, result.EffectiveContext.AclPolicyVersion);
        Assert.Equal(DenialReason.GroupNotGranted, Assert.Single(result.Denied).Reason);
    }

    [Fact]
    public async Task With_a_zero_TTL_revocation_is_seen_on_the_next_call()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "budget", Axis(0), group: "finance");

        Assert.Single((await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)])).Permitted);
        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        Assert.Empty((await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)])).Permitted);
    }

    [Fact]
    public async Task Regranting_returns_to_the_earlier_policy_version_and_the_evidence_is_served_again()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "budget", Axis(0), group: "finance");
        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        Assert.Empty((await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)])).Permitted);

        world.Grant("tenant-a", "alice", "Internal", "finance");
        var restored = await world.Guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)]);

        Assert.Single(restored.Permitted);
        Assert.False(restored.EntitlementsChanged);
    }

    [Fact]
    public async Task Editing_the_entitlement_file_revokes_within_the_reload_interval_plus_the_TTL()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var dir = Directory.CreateTempSubdirectory("smartdocs-entitlements-");
        try
        {
            var path = Path.Combine(dir.FullName, "entitlements.json");
            await File.WriteAllTextAsync(path, EntitlementSourceTests.EntitlementFile("finance"));
            using var source = FileEntitlementSource.Open(path, time);
            var world = new AuthorizationWorld(Ttl, time);
            var sink = new CapturingAlertSink();
            var guard = new DisclosureGuard(source, world.Registry, new TenantGuard(sink), sink,
                new DisclosureGuardOptions { EntitlementCacheTtl = Ttl }, time);
            var initial = await source.GetAsync("tenant-a", "alice");
            Assert.NotNull(initial);
            var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
            Assert.Equal(initial.PolicyVersion, ctx.AclPolicyVersion);
            var budget = await world.PublishAsync("tenant-a", "doc-fin", "budget", Axis(0), group: "finance");
            Assert.Single((await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)])).Permitted);

            await File.WriteAllTextAsync(path, EntitlementSourceTests.EntitlementFile());   // the edit IS the revocation

            time.Advance(FileEntitlementSource.DefaultReloadInterval + Ttl + TimeSpan.FromSeconds(1));
            var after = await guard.AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, [Hit(budget)]);

            Assert.Empty(after.Permitted);
            Assert.Equal(DenialReason.GroupNotGranted, Assert.Single(after.Denied).Reason);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
