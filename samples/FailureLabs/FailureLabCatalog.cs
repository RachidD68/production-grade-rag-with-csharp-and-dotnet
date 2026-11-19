using SmartDocs.FailureLabs.Labs;

namespace SmartDocs.FailureLabs;

/// <summary>The four in-solution labs, in chapter order. Reference only.</summary>
internal static class FailureLabCatalog
{
    public static IReadOnlyList<IFailureLab> All { get; } =
    [
        new FilteredAnnRecallLab(),
        new StaleGenerationLab(),
        new CrossTenantCacheLab(),
        new OrphansAfterRestartLab(),
    ];

    public static IFailureLab? Find(string name) =>
        All.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
}
