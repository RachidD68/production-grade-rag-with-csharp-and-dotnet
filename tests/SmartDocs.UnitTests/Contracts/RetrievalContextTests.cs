using System.Collections.Immutable;
using SmartDocs.Core.Authorization;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;
using static SmartDocs.UnitTests.Contracts.ContractFixtures;

namespace SmartDocs.UnitTests.Contracts;

public sealed class RetrievalContextTests
{
    [Fact]
    public void Filter_denies_another_tenant_and_an_unknown_owner()
    {
        var ctx = Context(tenant: "tenant-a");

        Assert.True(ctx.Permits(Meta(tenant: "tenant-a")));
        Assert.False(ctx.Permits(Meta(tenant: "tenant-b")));
        Assert.False(ctx.Permits(Meta(tenant: null)));
    }

    [Fact]
    public void Filter_denies_a_level_above_the_clearance()
    {
        var ctx = Context(clearance: "Internal");

        Assert.True(ctx.Permits(Meta(level: "Public")));
        Assert.True(ctx.Permits(Meta(level: "Internal")));
        Assert.False(ctx.Permits(Meta(level: "Restricted")));
        Assert.False(ctx.Permits(Meta(level: "Confidential")));
    }

    [Fact]
    public void Filter_denies_an_office_or_silo_mismatch()
    {
        var ctx = Context(office: "Paris", silo: "hr-policies");

        Assert.True(ctx.Permits(Meta(office: "Paris", silo: "hr-policies")));
        Assert.False(ctx.Permits(Meta(office: "Montreal", silo: "hr-policies")));
        Assert.False(ctx.Permits(Meta(office: "Paris", silo: "legal-contracts")));
    }

    [Fact]
    public void Filter_permits_a_null_access_group_and_denies_an_ungranted_one()
    {
        var granted = Context(groups: ["hr-managers"]);
        var none = Context(groups: []);

        Assert.True(granted.Permits(Meta(group: null)));
        Assert.True(granted.Permits(Meta(group: "hr-managers")));
        Assert.False(granted.Permits(Meta(group: "finance")));
        Assert.True(none.Permits(Meta(group: null)));
        Assert.False(none.Permits(Meta(group: "hr-managers")));
    }

    [Fact]
    public void Filter_has_no_generation_clause()
    {
        // Readers are pinned to the generation's physical index; the row stamp is audit only.
        var ctx = Context(generation: "g-2");

        Assert.True(ctx.Permits(Meta(generation: "g-1")));
        Assert.True(ctx.Permits(Meta(generation: null)));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("clearance")]
    [InlineData("office")]
    [InlineData("silo")]
    [InlineData("groups")]
    [InlineData("policy")]
    [InlineData("generation")]
    public void Partition_key_changes_with_each_entitlement_component(string component)
    {
        var baseline = Context(office: "Paris", silo: "hr-policies", groups: ["hr"]);

        var changed = component switch
        {
            "tenant" => baseline with { TenantId = "tenant-b" },
            "clearance" => baseline with { Security = baseline.Security with { ClearanceLevel = "Restricted" } },
            "office" => baseline with { Security = baseline.Security with { Office = "Montreal" } },
            "silo" => baseline with { Security = baseline.Security with { Silo = "legal-contracts" } },
            "groups" => baseline with { Groups = ImmutableHashSet.Create(StringComparer.Ordinal, "hr", "finance") },
            "policy" => baseline with { AclPolicyVersion = "acl:0000000000000000" },
            "generation" => baseline with { IndexGeneration = "g-2" },
            _ => throw new ArgumentOutOfRangeException(nameof(component)),
        };

        Assert.NotEqual(baseline.PartitionKey, changed.PartitionKey);
    }

    [Fact]
    public void Partition_key_ignores_request_subject_and_physical_index()
    {
        var ctx = Context();

        Assert.Equal(ctx.PartitionKey, (ctx with { RequestId = "req-2" }).PartitionKey);
        Assert.Equal(ctx.PartitionKey, (ctx with { SubjectId = "bob" }).PartitionKey);
        Assert.Equal(ctx.PartitionKey, (ctx with { PhysicalIndexName = "smartdocs__g-1-copy" }).PartitionKey);
    }

    [Fact]
    public void Partition_key_is_insensitive_to_group_order()
    {
        var ab = Context(groups: ["a", "b"]);
        var ba = Context(groups: ["b", "a"]);

        Assert.Equal(ab.PartitionKey, ba.PartitionKey);
        Assert.Equal(ab.AclPolicyVersion, ba.AclPolicyVersion);
    }

    [Fact]
    public void A_with_copy_recomputes_the_filter_and_the_partition_key()
    {
        var ctx = Context(tenant: "tenant-a");
        var row = Meta(tenant: "tenant-b");

        var moved = ctx with { TenantId = "tenant-b" };

        Assert.False(ctx.Permits(row));
        Assert.True(moved.Permits(row));
        Assert.True(moved.ToFilter().Matches(row));
        Assert.NotEqual(ctx.PartitionKey, moved.PartitionKey);
        Assert.NotEqual(ctx.PartitionKey, (ctx with { IndexGeneration = "g2" }).PartitionKey);
    }

    [Fact]
    public void WithEntitlements_applies_the_new_grants_and_keeps_the_request_pinning()
    {
        var ctx = Context(groups: ["hr-managers"], generation: "g-7", physicalIndex: "smartdocs__g-7", requestId: "req-9", subject: "alice");
        var row = Meta(group: "hr-managers");
        var revoked = Grants("Internal");

        var effective = ctx.WithEntitlements(revoked);

        Assert.True(ctx.Permits(row));
        Assert.False(effective.Permits(row));
        Assert.NotEqual(ctx.PartitionKey, effective.PartitionKey);
        Assert.Equal(revoked.PolicyVersion, effective.AclPolicyVersion);
        Assert.Equal(
            (ctx.TenantId, ctx.SubjectId, ctx.IndexGeneration, ctx.PhysicalIndexName, ctx.RequestId),
            (effective.TenantId, effective.SubjectId, effective.IndexGeneration, effective.PhysicalIndexName, effective.RequestId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("tenant/a")]
    [InlineData("tenant@a")]
    public void Tenant_id_must_be_non_empty_without_separators(string tenant) =>
        Assert.ThrowsAny<ArgumentException>(() => Context(tenant: tenant));

    // Edition2.Labs CacheIdentity checks, carried over (revocation, tenant, generation).

    [Fact]
    public void Labs_revocation_changes_the_cache_identity()
    {
        var scope = Context(groups: ["reader"]);
        var revoked = scope.WithEntitlements(Grants("Internal"));

        Assert.NotEqual(scope.PartitionKey, revoked.PartitionKey);
        Assert.False(revoked.Permits(Meta(group: "reader")));
    }

    [Fact]
    public void Labs_identical_questions_in_two_tenants_cannot_share_the_key()
    {
        var scope = Context(tenant: "tenant-a", groups: ["reader"]);

        Assert.NotEqual(scope.PartitionKey, (scope with { TenantId = "tenant-b" }).PartitionKey);
    }

    [Fact]
    public void Labs_index_generation_participates_in_the_cache_key()
    {
        var scope = Context(generation: "g2", groups: ["reader"]);

        Assert.NotEqual(scope.PartitionKey, (scope with { IndexGeneration = "g3" }).PartitionKey);
    }

    [Fact]
    public void Labs_tenant_b_row_with_the_same_document_id_is_filtered_out()
    {
        var scope = Context(tenant: "tenant-a", groups: ["reader"]);
        var candidates = new[]
        {
            Meta("doc-1", tenant: "tenant-a", group: "reader"),
            Meta("doc-1", tenant: "tenant-b", group: "reader"),
            Meta("doc-2", tenant: "tenant-a", group: "finance"),
        };

        var visible = candidates.Where(scope.Permits).ToList();

        var only = Assert.Single(visible);
        Assert.Equal(("tenant-a", "doc-1"), (only.TenantId, only.Id));
    }
}
