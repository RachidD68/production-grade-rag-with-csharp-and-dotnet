namespace SmartDocs.FailureLabs.Tests;

internal static class LabAssert
{
    /// <summary>The observation, printed, so a failing assertion shows the evidence.</summary>
    public static string Describe(LabObservation observation) =>
        $"{observation.Lab} ({observation.Variant}): invariant holds = {observation.InvariantHolds}; "
        + string.Join("; ", observation.Evidence.Select(e => $"{e.Key}={e.Value}"));

    public static void Holds(LabObservation observation) =>
        Assert.True(observation.InvariantHolds, "Invariant broken: " + Describe(observation));

    public static void Breaks(LabObservation observation) =>
        Assert.False(observation.InvariantHolds, "The broken variant kept the invariant: " + Describe(observation));

    public static void Ran(IFailureLab lab, LabVariant variant, LabObservation observation)
    {
        Assert.Equal(lab.Name, observation.Lab);
        Assert.Equal(lab.Invariant, observation.Invariant);
        Assert.Equal(variant, observation.Variant);
    }
}
