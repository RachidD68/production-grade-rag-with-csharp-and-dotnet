namespace SmartDocs.IntegrationTests;

/// <summary>
/// A <see cref="FactAttribute"/> for live-service tests: unless the gate
/// environment variable is set to <c>1</c>, the test is reported as
/// <b>Skipped</b> with the reason, instead of returning early and being counted
/// as a pass. (The first edition's gated tests returned early, so a run without
/// any service still reported every integration test as passed.)
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresEnvFactAttribute : FactAttribute
{
    /// <param name="gateVariable">The environment variable that must equal <c>1</c>.</param>
    /// <param name="howToRun">What to start or configure before setting the gate.</param>
    public RequiresEnvFactAttribute(string gateVariable, string howToRun)
    {
        GateVariable = gateVariable;
        if (Environment.GetEnvironmentVariable(gateVariable) != "1")
        {
            Skip = $"Live-service test: set {gateVariable}=1 and {howToRun}.";
        }
    }

    /// <summary>The environment variable that opens the gate.</summary>
    public string GateVariable { get; }
}
