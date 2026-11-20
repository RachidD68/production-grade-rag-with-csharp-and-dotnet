using SmartDocs.Core.Authorization;
using SmartDocs.Core.Hashing;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;

namespace SmartDocs.UnitTests.Contracts;

/// <summary>
/// Golden digests that pin the input order of <see cref="RetrievalContext.PartitionKey"/>
/// (sorted groups last) and <see cref="Entitlements.PolicyVersion"/> (disabled before the
/// sorted groups). Changing either order changes every cache partition and every policy
/// version, so these values must only move on purpose.
/// </summary>
public sealed class DigestOrderTests
{
    private const string GoldenPolicyVersion = "acl:5bcc09185f9ffcb1";
    private const string GoldenDisabledPolicyVersion = "acl:9d183587ffbfd1a7";
    private const string GoldenPartitionKey = "c9d2ae3bfca25127bd0edbcc407276ecc88a9300995900b79070e3313264642e";

    private static Entitlements Sample(bool disabled = false) =>
        Grants("Confidential", "paris", "legal", "hr", "finance") with { Disabled = disabled };

    [Fact]
    public void PolicyVersion_matches_the_golden_digest()
    {
        Assert.Equal(GoldenPolicyVersion, Sample().PolicyVersion);
        Assert.Equal(GoldenDisabledPolicyVersion, Sample(disabled: true).PolicyVersion);
    }

    [Fact]
    public void PolicyVersion_hashes_disabled_before_the_sorted_groups()
    {
        var expected = "acl:" + KeyDigest.Of("Confidential", "paris", "legal", "enabled", "2", "finance", "hr")[..16];

        Assert.Equal(expected, Sample().PolicyVersion);
    }

    [Fact]
    public void PartitionKey_matches_the_golden_digest()
    {
        var context = Context(
            clearance: "Confidential", office: "paris", silo: "legal",
            groups: ["hr", "finance"], generation: "g-7");

        Assert.Equal(GoldenPolicyVersion, context.AclPolicyVersion);
        Assert.Equal(GoldenPartitionKey, context.PartitionKey);
    }

    [Fact]
    public void PartitionKey_hashes_the_sorted_groups_last()
    {
        var context = Context(
            clearance: "Confidential", office: "paris", silo: "legal",
            groups: ["hr", "finance"], generation: "g-7");

        var expected = KeyDigest.Of(
            "tenant-a", "Confidential", "paris", "legal", GoldenPolicyVersion, "g-7", "2", "finance", "hr");

        Assert.Equal(expected, context.PartitionKey);
    }
}
