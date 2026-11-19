using SmartDocs.FailureLabs.Labs;

namespace SmartDocs.FailureLabs.Tests;

public sealed class FilteredAnnRecallTests
{
    private readonly FilteredAnnRecallLab _lab = new();

    [Fact]
    public async Task Invariant_holds_for_the_selected_variant()
    {
        // Red on purpose when SMARTDOCS_LAB_FILTERED_ANN_RECALL=broken (Chapter 28).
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
        Assert.Equal("2 %", e["tenantShare"]);
        Assert.Equal("50", e["ef"]);
        // Every one of the ef candidates belongs to the large tenant: the post-filter keeps none.
        Assert.Equal("0", e["candidatesFromTenant"]);
        Assert.Equal("0", e["returned"]);
        Assert.Equal("0.00", e["recall@5"]);
        Assert.Equal("1.00", e["exactRecall@5"]);
    }

    [Fact]
    public async Task Fixed_variant_restores_the_invariant()
    {
        var observation = await _lab.RunAsync(LabVariant.Fixed);
        var e = observation.Evidence;

        LabAssert.Ran(_lab, LabVariant.Fixed, observation);
        LabAssert.Holds(observation);
        Assert.Equal("5", e["returned"]);
        Assert.Equal("1.00", e["recall@5"]);
        Assert.Equal(e["exactRecall@5"], e["recall@5"]);
    }
}
