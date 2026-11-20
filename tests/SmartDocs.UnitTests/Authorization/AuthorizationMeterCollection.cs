namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// Runs the tests that emit or listen to the process-wide <c>SmartDocs.Authorization</c>
/// meter one at a time: a <see cref="System.Diagnostics.Metrics.MeterListener"/> sees every
/// <c>smartdocs.authz.denied</c> measurement in the process, so a parallel test that denies
/// at the same boundary would add measurements to another test's count.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AuthorizationMeterGroup
{
    public const string Name = "authorization-meter";
}
