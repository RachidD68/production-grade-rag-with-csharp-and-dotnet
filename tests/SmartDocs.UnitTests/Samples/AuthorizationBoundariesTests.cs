using RagInDotNet.Samples.AuthorizationBoundaries;
using SmartDocs.Core.Authorization;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The Chapter 13 sample: two tenants that both own a document <c>doc-1</c>, an access
/// group, a revocation that takes effect within the entitlement cache TTL, and every
/// guard call printed with its boundary.
/// </summary>
public sealed class AuthorizationBoundariesTests
{
    [Fact]
    public async Task Two_tenants_own_the_same_document_id_under_different_storage_keys()
    {
        var report = await BoundariesDemo.RunAsync();

        Assert.Equal(report.ContosoDocOne.ChunkId, report.FabrikamDocOne.ChunkId);
        Assert.NotEqual(report.ContosoDocOne, report.FabrikamDocOne);
        Assert.Equal("contoso", report.ContosoDocOne.TenantId);
        Assert.Equal("fabrikam", report.FabrikamDocOne.TenantId);
    }

    [Fact]
    public async Task Each_tenant_retrieves_its_own_doc_1_and_never_the_other()
    {
        var report = await BoundariesDemo.RunAsync();

        Assert.Contains("Contoso", report.ContosoAnswerSource, StringComparison.Ordinal);
        Assert.Contains("Fabrikam", report.FabrikamAnswerSource, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Crossings, c => c.Boundary == DisclosureBoundary.VectorSearch
            && c.Permitted.Any(p => !p.StartsWith(c.Tenant + "/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Only_permitted_evidence_reaches_the_external_reranker_and_each_denial_has_its_reason()
    {
        var report = await BoundariesDemo.RunAsync();

        var sent = Assert.Single(report.SentToExternalReranker);
        Assert.StartsWith("contoso/doc-1#0@", sent, StringComparison.Ordinal);
        var rerank = Assert.Single(report.Crossings, c => c.Boundary == DisclosureBoundary.ExternalReranker);
        Assert.Equal(
            new HashSet<DenialReason> { DenialReason.WrongTenant, DenialReason.GroupNotGranted, DenialReason.ClearanceExceeded },
            rerank.Denied.Select(d => d.Reason).ToHashSet());
        Assert.Equal(3, rerank.Denied.Count);
        Assert.Contains("tenant-leak-prevented", report.Incidents);
    }

    [Fact]
    public async Task A_revoked_group_is_still_served_inside_the_TTL_and_denied_after_it()
    {
        var report = await BoundariesDemo.RunAsync();

        Assert.Equal(1, report.BudgetHitsBeforeRevocation);
        Assert.Equal(1, report.BudgetHitsInsideTtl);
        Assert.Equal(0, report.BudgetHitsAfterTtl);
        Assert.Equal(0, report.BudgetHitsInNewRequest);
        Assert.Contains(report.Crossings, c => c.Boundary == DisclosureBoundary.RetrievalCache
            && c.EntitlementsChanged && c.Denied.Any(d => d.Reason == DenialReason.GroupNotGranted));
    }

    [Fact]
    public async Task A_replayed_answer_is_withheld_after_revocation_and_for_another_tenant()
    {
        var report = await BoundariesDemo.RunAsync();

        Assert.True(report.ReplayAfterRevocationWithheld);
        Assert.True(report.CrossTenantReplayWithheld);
        Assert.Contains(report.Crossings, c => c.Boundary == DisclosureBoundary.Citation
            && c.Tenant == "fabrikam" && c.Denied.Any(d => d.Reason == DenialReason.WrongTenant));
    }

    [Fact]
    public async Task Every_guard_call_is_printed_with_its_boundary()
    {
        var report = await BoundariesDemo.RunAsync();

        var text = string.Join('\n', report.Lines);
        foreach (var boundary in new[]
                 {
                     DisclosureBoundary.VectorSearch, DisclosureBoundary.ExternalReranker,
                     DisclosureBoundary.RetrievalCache, DisclosureBoundary.Citation,
                 })
        {
            Assert.Contains(report.Crossings, c => c.Boundary == boundary);
            Assert.Contains($"[{boundary}]", text, StringComparison.Ordinal);
        }
    }
}
