using SmartDocs.FailureLabs.Labs;

namespace SmartDocs.FailureLabs.Tests;

public sealed class OrphansAfterRestartTests
{
    private readonly OrphansAfterRestartLab _lab = new();

    [Fact]
    public async Task Invariant_holds_for_the_selected_variant()
    {
        // Red on purpose when SMARTDOCS_LAB_ORPHANS_AFTER_RESTART=broken (Chapter 28).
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
        Assert.Equal("Volatile", e["registryDurability"]);
        Assert.Equal("3", e["rowsBeforeRestart"]);
        // The re-created registry is empty: the delete event finds no prior chunk set.
        Assert.Equal("False", e["priorVersionKnownAfterRestart"]);
        Assert.Equal("0", e["deletedRows"]);
        Assert.Equal("3", e["rowsAfterDelete"]);
    }

    [Fact]
    public async Task Fixed_variant_restores_the_invariant()
    {
        var observation = await _lab.RunAsync(LabVariant.Fixed);
        var e = observation.Evidence;

        LabAssert.Ran(_lab, LabVariant.Fixed, observation);
        LabAssert.Holds(observation);
        Assert.Equal("Durable", e["registryDurability"]);
        Assert.Equal("3", e["rowsBeforeRestart"]);
        Assert.Equal("True", e["priorVersionKnownAfterRestart"]);
        Assert.Equal("3", e["deletedRows"]);
        Assert.Equal("0", e["rowsAfterDelete"]);
    }
}
