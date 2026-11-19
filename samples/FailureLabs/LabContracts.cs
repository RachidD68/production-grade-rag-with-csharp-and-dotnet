using System.Globalization;

namespace SmartDocs.FailureLabs;

/// <summary>Which state of a failure lab to run.</summary>
public enum LabVariant
{
    /// <summary>The lab composes its known-broken component, copied from the defect it reproduces.</summary>
    Broken,

    /// <summary>The lab composes the real SmartDocs components that fix the defect.</summary>
    Fixed,
}

/// <summary>What one run of a failure lab observed.</summary>
/// <param name="Lab">The lab's name, for example <c>cross-tenant-cache</c>.</param>
/// <param name="Variant">The state that ran.</param>
/// <param name="Invariant">The production invariant the lab checks, in one sentence.</param>
/// <param name="InvariantHolds"><see langword="true"/> when the run kept the invariant.</param>
/// <param name="Evidence">The measured facts behind the verdict, keyed by name, formatted with the invariant culture.</param>
public sealed record LabObservation(
    string Lab,
    LabVariant Variant,
    string Invariant,
    bool InvariantHolds,
    IReadOnlyDictionary<string, string> Evidence);

/// <summary>
/// One production failure, reproduced in a broken state and prevented in a fixed
/// state. A lab is deterministic and offline: no model, no key and no service.
/// </summary>
public interface IFailureLab
{
    /// <summary>The lab's name: lower-case words joined by hyphens.</summary>
    string Name { get; }

    /// <summary>The invariant the lab checks.</summary>
    string Invariant { get; }

    /// <summary>Run the lab in <paramref name="variant"/> and report what it observed.</summary>
    /// <param name="variant">The state to run.</param>
    /// <param name="ct">Cancels the run.</param>
    Task<LabObservation> RunAsync(LabVariant variant, CancellationToken ct = default);
}

/// <summary>Chooses a lab's state from the environment, so a reader can turn its test red.</summary>
public static class LabVariantSelector
{
    /// <summary>The prefix of the per-lab variable: <c>SMARTDOCS_LAB_</c>.</summary>
    public const string VariablePrefix = "SMARTDOCS_LAB_";

    /// <summary>
    /// <c>SMARTDOCS_LAB_{NAME}=broken</c> selects <see cref="LabVariant.Broken"/>; anything
    /// else, including an unset variable, selects <see cref="LabVariant.Fixed"/>.
    /// </summary>
    /// <param name="labName">The lab's name, for example <c>cross-tenant-cache</c>.</param>
    /// <returns>The selected state.</returns>
    public static LabVariant FromEnvironment(string labName) =>
        string.Equals(Environment.GetEnvironmentVariable(VariableFor(labName))?.Trim(), "broken", StringComparison.OrdinalIgnoreCase)
            ? LabVariant.Broken
            : LabVariant.Fixed;

    /// <summary>The variable that selects <paramref name="labName"/>'s state, for example <c>SMARTDOCS_LAB_CROSS_TENANT_CACHE</c>.</summary>
    /// <param name="labName">The lab's name.</param>
    /// <returns>The variable name.</returns>
    public static string VariableFor(string labName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(labName);
        return VariablePrefix + labName.Trim().Replace('-', '_').ToUpper(CultureInfo.InvariantCulture);
    }
}
