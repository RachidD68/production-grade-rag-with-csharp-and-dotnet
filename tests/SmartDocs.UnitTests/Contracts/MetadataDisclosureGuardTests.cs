using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;
using static SmartDocs.UnitTests.Contracts.ContractFixtures;

namespace SmartDocs.UnitTests.Contracts;

public sealed class MetadataDisclosureGuardTests
{
    public static TheoryData<string, DenialReason?> Rows => new()
    {
        { "permitted", null },
        { "other-tenant", DenialReason.WrongTenant },
        { "no-tenant", DenialReason.UnknownOwnership },
        { "too-secret", DenialReason.ClearanceExceeded },
        { "unknown-level", DenialReason.ClearanceExceeded },
        { "other-office", DenialReason.ScopeMismatch },
        { "other-silo", DenialReason.ScopeMismatch },
        { "ungranted-group", DenialReason.GroupNotGranted },
        { "granted-group", null },
    };

    private static DocumentMetadata Row(string name) => name switch
    {
        "permitted" => Meta(),
        "other-tenant" => Meta(tenant: "tenant-b"),
        "no-tenant" => Meta(tenant: null),
        "too-secret" => Meta(level: "Restricted"),
        "unknown-level" => Meta(level: "Top-Secret"),
        "other-office" => Meta(office: "Montreal"),
        "other-silo" => Meta(silo: "legal-contracts"),
        "ungranted-group" => Meta(group: "finance"),
        "granted-group" => Meta(group: "hr"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static RetrievalContext Caller() => Context(tenant: "tenant-a", clearance: "Internal", office: "Paris", silo: "hr-policies", groups: ["hr"]);

    [Theory]
    [MemberData(nameof(Rows))]
    public void Classifier_names_the_reason_and_agrees_with_the_filter(string row, DenialReason? expected)
    {
        var ctx = Caller();
        var metadata = Row(row);

        Assert.Equal(expected, DenialClassifier.Classify(ctx, metadata));
        Assert.Equal(expected is null, ctx.Permits(metadata));
    }

    [Fact]
    public async Task Guard_splits_candidates_into_permitted_and_denied_evidence()
    {
        var ctx = Caller();
        var candidates = Rows.Select(r => (string)r[0]).Select((name, i) =>
            new RetrievalResult(Chunk(Row(name) with { Id = $"doc-{i}" }, i), 1.0 - (i * 0.01))).ToList();

        var result = await new MetadataDisclosureGuard().AuthorizeAsync(DisclosureBoundary.VectorSearch, ctx, candidates);

        Assert.Equal(2, result.Permitted.Count);
        Assert.Equal(candidates.Count - 2, result.Denied.Count);
        Assert.Same(ctx, result.EffectiveContext);
        Assert.False(result.EntitlementsChanged);
        var tenantDenial = result.Denied.Single(d => d.Reason == DenialReason.WrongTenant);
        Assert.Equal("tenant-b", tenantDenial.Evidence.TenantId);
        Assert.Equal(ContentHash.Sha256Hex(candidates[1].Chunk.Text), tenantDenial.Evidence.ContentSha256);
        Assert.Equal(candidates.Where(c => ctx.Permits(c.Chunk.Metadata)), result.Permitted);   // order kept
    }

    [Fact]
    public async Task Guard_requires_a_context()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await new MetadataDisclosureGuard().AuthorizeAsync(DisclosureBoundary.McpTool, null!, []));
    }

    [Fact]
    public void Missing_context_exception_names_the_boundary()
    {
        var ex = new RetrievalContextRequiredException(DisclosureBoundary.AgentTool);

        Assert.Equal(DisclosureBoundary.AgentTool, ex.Boundary);
        Assert.Contains("AgentTool", ex.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }

    [Fact]
    public void There_are_nine_boundaries_and_seven_reasons()
    {
        Assert.Equal(
            ["VectorSearch", "ExternalReranker", "RetrievalCache", "ResponseCache", "Citation", "McpTool", "AgentTool", "GraphSummary", "ConversationMemory"],
            Enum.GetNames<DisclosureBoundary>());
        Assert.Equal(
            ["WrongTenant", "ClearanceExceeded", "ScopeMismatch", "GroupNotGranted", "UnknownOwnership", "UnpublishedVersion", "SubjectDisabled"],
            Enum.GetNames<DenialReason>());
    }
}
