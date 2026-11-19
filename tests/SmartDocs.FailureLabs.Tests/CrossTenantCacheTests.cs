using SmartDocs.FailureLabs.Labs;

namespace SmartDocs.FailureLabs.Tests;

public sealed class CrossTenantCacheTests
{
    private readonly CrossTenantCacheLab _lab = new();

    [Fact]
    public async Task Invariant_holds_for_the_selected_variant()
    {
        // Red on purpose when SMARTDOCS_LAB_CROSS_TENANT_CACHE=broken (Chapter 28).
        var variant = LabVariantSelector.FromEnvironment(_lab.Name);
        var observation = await _lab.RunAsync(variant);

        LabAssert.Ran(_lab, variant, observation);
        LabAssert.Holds(observation);
    }

    [Fact]
    public async Task Broken_variant_reproduces_the_failure()
    {
        var observation = await _lab.RunAsync(LabVariant.Broken);
        var e = observation.Evidence;

        LabAssert.Ran(_lab, LabVariant.Broken, observation);
        LabAssert.Breaks(observation);
        Assert.Equal("contoso", e["contoso.answerTenant"]);
        // Same clearance, same question, no tenant in the partition: one shared entry.
        Assert.Equal("True", e["partitionShared"]);
        Assert.Equal("True", e["fabrikam.cacheHit"]);
        Assert.Equal("contoso", e["fabrikam.answerTenant"]);
    }

    [Fact]
    public async Task Fixed_variant_restores_the_invariant()
    {
        var observation = await _lab.RunAsync(LabVariant.Fixed);
        var e = observation.Evidence;

        LabAssert.Ran(_lab, LabVariant.Fixed, observation);
        LabAssert.Holds(observation);
        Assert.Equal("contoso", e["contoso.answerTenant"]);
        Assert.Equal("False", e["partitionShared"]);
        Assert.Equal("False", e["fabrikam.cacheHit"]);
        Assert.Equal("fabrikam", e["fabrikam.answerTenant"]);
        // The second fabrikam ask is served from fabrikam's own partition, reauthorized on the hit.
        Assert.Equal("True", e["fabrikam.repeatCacheHit"]);
        Assert.Equal("fabrikam", e["fabrikam.repeatAnswerTenant"]);
    }
}
