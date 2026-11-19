namespace SmartDocs.FailureLabs.Tests;

public sealed class LabVariantSelectorTests
{
    // A name no real lab uses, so setting its variable never races a lab test.
    private const string Probe = "selector-probe";

    [Fact]
    public void The_variable_is_the_upper_case_name_with_underscores() =>
        Assert.Equal("SMARTDOCS_LAB_CROSS_TENANT_CACHE", LabVariantSelector.VariableFor("cross-tenant-cache"));

    [Theory]
    [InlineData(null, LabVariant.Fixed)]
    [InlineData("", LabVariant.Fixed)]
    [InlineData("fixed", LabVariant.Fixed)]
    [InlineData("yes", LabVariant.Fixed)]
    [InlineData("broken", LabVariant.Broken)]
    [InlineData("BROKEN", LabVariant.Broken)]
    [InlineData(" Broken ", LabVariant.Broken)]
    public void Only_broken_selects_the_broken_variant(string? value, LabVariant expected)
    {
        var variable = LabVariantSelector.VariableFor(Probe);
        try
        {
            Environment.SetEnvironmentVariable(variable, value);
            Assert.Equal(expected, LabVariantSelector.FromEnvironment(Probe));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void Every_lab_has_a_distinct_hyphenated_name()
    {
        var names = FailureLabCatalog.All.Select(l => l.Name).ToList();

        Assert.Equal(["filtered-ann-recall", "stale-generation", "cross-tenant-cache", "orphans-after-restart"], names);
        Assert.All(FailureLabCatalog.All, l => Assert.False(string.IsNullOrWhiteSpace(l.Invariant)));
    }
}
