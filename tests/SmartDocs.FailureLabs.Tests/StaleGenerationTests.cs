using SmartDocs.FailureLabs.Labs;

namespace SmartDocs.FailureLabs.Tests;

public sealed class StaleGenerationTests
{
    private readonly StaleGenerationLab _lab = new();

    [Fact]
    public async Task Invariant_holds_for_the_selected_variant()
    {
        // Red on purpose when SMARTDOCS_LAB_STALE_GENERATION=broken (Chapter 28).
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
        Assert.Equal(e["g1"], e["request1.generation"]);
        Assert.Equal(e["g2"], e["pointerAfterPublish"]);
        // The repeated question is a cache hit under the partition captured at startup.
        Assert.Equal("True", e["request2.cacheHit"]);
        Assert.Equal(e["g1"], e["request2.generation"]);
        // A new question misses the cache, but the reader kept its first alias resolution.
        Assert.Equal("False", e["request3.cacheHit"]);
        Assert.Equal(e["g1"], e["request3.generation"]);
        Assert.Contains("twenty vacation days", e["request3.answer"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fixed_variant_restores_the_invariant()
    {
        var observation = await _lab.RunAsync(LabVariant.Fixed);
        var e = observation.Evidence;

        LabAssert.Ran(_lab, LabVariant.Fixed, observation);
        LabAssert.Holds(observation);
        Assert.Equal(e["g1"], e["request1.generation"]);
        Assert.Equal(e["g2"], e["pointerAfterPublish"]);
        // The pinned generation is part of the cache partition: the repeated question misses.
        Assert.Equal("False", e["request2.cacheHit"]);
        Assert.Equal(e["g2"], e["request2.generation"]);
        Assert.Equal("False", e["request3.cacheHit"]);
        Assert.Equal(e["g2"], e["request3.generation"]);
        Assert.Contains("twenty-five vacation days", e["request2.answer"], StringComparison.Ordinal);
        Assert.Contains("twenty-five vacation days", e["request3.answer"], StringComparison.Ordinal);
    }
}
