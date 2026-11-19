using SmartDocs.Core.Authorization;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;

namespace SmartDocs.UnitTests.Contracts;

public sealed class EntitlementsTests
{
    [Fact]
    public async Task Equal_entitlements_of_two_subjects_have_the_same_policy_version()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", Grants("Internal", "Paris", null, "hr", "readers"));
        source.Set("tenant-a", "bob", Grants("Internal", "Paris", null, "readers", "hr"));

        var alice = (await source.GetAsync("tenant-a", "alice"))!;
        var bob = (await source.GetAsync("tenant-a", "bob"))!;

        Assert.Equal(alice.PolicyVersion, bob.PolicyVersion);
        Assert.StartsWith("acl:", alice.PolicyVersion, StringComparison.Ordinal);
        Assert.Equal(4 + 16, alice.PolicyVersion.Length);
    }

    [Fact]
    public async Task Revoke_changes_the_version_and_a_regrant_restores_it()
    {
        var source = new InMemoryEntitlementSource();
        var granted = Grants("Internal", null, null, "hr", "readers");
        source.Set("tenant-a", "alice", granted);
        var before = (await source.GetAsync("tenant-a", "alice"))!.PolicyVersion;

        source.Revoke("tenant-a", "alice", "hr");
        var revoked = (await source.GetAsync("tenant-a", "alice"))!;

        Assert.NotEqual(before, revoked.PolicyVersion);
        Assert.DoesNotContain("hr", revoked.Groups);
        Assert.Contains("readers", revoked.Groups);

        source.Set("tenant-a", "alice", granted);
        Assert.Equal(before, (await source.GetAsync("tenant-a", "alice"))!.PolicyVersion);
    }

    [Fact]
    public void Every_component_and_the_disabled_flag_move_the_version()
    {
        var baseline = Grants("Internal", "Paris", "hr-policies", "hr");

        Assert.NotEqual(baseline.PolicyVersion, Grants("Restricted", "Paris", "hr-policies", "hr").PolicyVersion);
        Assert.NotEqual(baseline.PolicyVersion, Grants("Internal", "Montreal", "hr-policies", "hr").PolicyVersion);
        Assert.NotEqual(baseline.PolicyVersion, Grants("Internal", "Paris", null, "hr").PolicyVersion);
        Assert.NotEqual(baseline.PolicyVersion, Grants("Internal", "Paris", "hr-policies").PolicyVersion);
        Assert.NotEqual(baseline.PolicyVersion, (baseline with { Disabled = true }).PolicyVersion);
    }

    [Fact]
    public async Task Disable_and_unknown_subjects()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", Grants("Internal"));

        source.Disable("tenant-a", "alice");

        Assert.True((await source.GetAsync("tenant-a", "alice"))!.Disabled);
        Assert.Null(await source.GetAsync("tenant-a", "nobody"));
        Assert.Null(await source.GetAsync("tenant-b", "alice"));   // entitlements are per tenant
    }
}
