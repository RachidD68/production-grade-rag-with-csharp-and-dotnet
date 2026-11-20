using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;
using SmartDocs.Mcp;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Operations;

/// <summary>Builders shared by the erasure tests.</summary>
internal static class ErasureTestData
{
    /// <summary>A complete, verified run with one vector-store line.</summary>
    public static DeletionAuditEntry Completed(
        DateTimeOffset received,
        DateTimeOffset completed,
        ErasureExtension? extension = null,
        string subjectId = "usr-alice") =>
        new(
            RequestId: "req-1",
            SubjectId: subjectId,
            RequestedBy: "dpo@contoso.com",
            ReceivedAt: received,
            Extension: extension,
            Stores:
            [
                new ErasureStoreResult("vector-store", ErasureStage.Index, RecordsErased: 1, RecordsRedacted: null,
                    Remaining: 0, Verified: true, CompletedAt: completed),
            ],
            Complete: true,
            CompletedUtc: completed);
}

public sealed class ErasureComplianceTests
{
    private static readonly EcdsaErasureReceiptSigner ReceiptSigner = EcdsaErasureReceiptSigner.Create("unit-test-receipt-key");

    private const string Reason = "Complex request: 14 source systems to search.";

    [Fact]
    public void Deadline_31_January_is_28_February_so_1_March_is_late()
    {
        var received = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ReceiptSigner);
        var receipt = gen.Build(ErasureTestData.Completed(received, new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 2, 28, 10, 0, 0, TimeSpan.Zero), receipt.DueAt);
        Assert.False(receipt.SlaMet);
    }

    [Fact]
    public void Deadline_5_March_answered_5_April_is_on_time()
    {
        var received = new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ReceiptSigner);
        var receipt = gen.Build(ErasureTestData.Completed(received, new DateTimeOffset(2026, 4, 5, 9, 0, 0, TimeSpan.Zero)));
        Assert.True(receipt.SlaMet);
        Assert.False(receipt.Extended);
    }

    [Theory]
    [InlineData(2026, 1, 31, 2026, 2, 28)] // clamps to the end of a short month
    [InlineData(2028, 1, 31, 2028, 2, 29)] // leap year
    [InlineData(2028, 2, 29, 2028, 3, 29)] // received on 29 February
    [InlineData(2026, 3, 5, 2026, 4, 5)]
    public void CalendarMonthDeadlinePolicy_counts_one_calendar_month(
        int ry, int rm, int rd, int dy, int dm, int dd)
    {
        var received = new DateTimeOffset(ry, rm, rd, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, extension: null);
        Assert.Equal(new DateTimeOffset(dy, dm, dd, 10, 0, 0, TimeSpan.Zero), deadline.DueAt);
        Assert.False(deadline.Extended);
    }

    [Fact]
    public void CalendarMonthDeadlinePolicy_extends_to_three_months_when_notice_sent_in_first_month()
    {
        var received = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, new ErasureExtension(received.AddDays(20), Reason));
        Assert.True(deadline.Extended);
        Assert.Equal(Reason, deadline.ExtensionReason);
        Assert.Equal(new DateTimeOffset(2026, 4, 30, 10, 0, 0, TimeSpan.Zero), deadline.DueAt);
    }

    [Fact]
    public void CalendarMonthDeadlinePolicy_ignores_an_extension_notice_sent_after_the_first_month()
    {
        var received = new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, new ErasureExtension(received.AddMonths(1).AddDays(1), Reason));
        Assert.False(deadline.Extended);
        Assert.Null(deadline.ExtensionReason);
        Assert.Equal(received.AddMonths(1), deadline.DueAt);
    }

    [Fact]
    public void Receipt_with_lawful_extension_meets_sla_against_the_extended_date()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ReceiptSigner);
        var receipt = gen.Build(ErasureTestData.Completed(received, received.AddDays(45),
            extension: new ErasureExtension(received.AddDays(10), Reason)));
        Assert.True(receipt.Extended);
        Assert.Equal(Reason, receipt.ExtensionReason);
        Assert.Equal(received.AddMonths(3), receipt.DueAt);
        Assert.True(receipt.SlaMet);
    }

    [Fact]
    public void Receipt_is_refused_for_an_incomplete_erasure()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var incomplete = ErasureTestData.Completed(received, received.AddDays(1)) with { Complete = false };
        var gen = new ErasureReceiptGenerator(ReceiptSigner);
        Assert.Throws<InvalidOperationException>(() => gen.Build(incomplete));
    }

    [Fact]
    public void Receipt_states_what_it_does_not_cover()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var receipt = new ErasureReceiptGenerator(ReceiptSigner).Build(ErasureTestData.Completed(received, received.AddDays(1)));
        Assert.Contains(receipt.OutOfScope, s => s.StartsWith("Backups and snapshots", StringComparison.Ordinal));
        Assert.Contains(receipt.OutOfScope, s => s.Contains("Qdrant", StringComparison.Ordinal));
    }

    [Fact]
    public void Receipt_without_extension_has_no_reason_and_is_due_after_one_month()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var receipt = new ErasureReceiptGenerator(ReceiptSigner).Build(ErasureTestData.Completed(received, received.AddDays(45)));
        Assert.False(receipt.Extended);
        Assert.Null(receipt.ExtensionReason);
        Assert.Equal(received.AddMonths(1), receipt.DueAt);
        Assert.False(receipt.SlaMet);
        Assert.DoesNotContain("extensionReason", ErasureReceiptGenerator.ToJson(receipt), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Extension_requires_a_recorded_reason(string reason) =>
        Assert.ThrowsAny<ArgumentException>(() => new ErasureExtension(DateTimeOffset.UtcNow, reason));

    // --- Replay after an erasure or a revocation (explanation panel, compliance dashboard) ---

    private const string Budget = "The 2026 budget is frozen.";
    private const string Leave = "Employees get 25 days.";

    private static async Task<(AuthorizationWorld World, RetrievalContext Alice, DocumentChunk Budget, DocumentChunk Leave, ExplanationContext Answer)> AnsweredAsync()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var alice = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", Budget, Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", Leave, Axis(1));
        IReadOnlyList<RetrievalResult> sources = [Hit(budget), Hit(leave)];
        const string text = "The budget is frozen [Source 1]. Leave is 25 days [Source 2].";
        var answer = new ExplanationContext(text, 0.9, CitationPipeline.ExtractCitations(text, sources), ["retrieved 2 sources"], "chat-model", "2026-01-01");
        return (world, alice, budget, leave, answer);
    }

    private static ExplanationPanel HighRiskPanel(AuthorizationWorld world) =>
        new(new FixedRiskClassifier(RiskClassification.High), new CitationReauthorizer(world.Guard));

    [Fact]
    public async Task A_fresh_panel_shows_each_citations_evidence_pin()
    {
        var (_, _, budget, leave, answer) = await AnsweredAsync();

        var view = new ExplanationPanel(new FixedRiskClassifier(RiskClassification.High)).Render(answer);

        Assert.False(view.AnswerWithheld);
        Assert.Equal(answer.Answer, view.Answer);
        Assert.Equal([budget.StorageKey, leave.StorageKey], view.Evidence.Select(e => e.StorageKey));
        Assert.Equal(ContentHash.Sha256Hex(Budget), view.Evidence[0].ContentSha256);
    }

    [Fact]
    public async Task A_replayed_panel_after_revocation_withholds_the_answer_and_the_revoked_citation()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        var view = await HighRiskPanel(world).RenderReplayAsync(alice, answer, [Hit(budget), Hit(leave)]);

        Assert.True(view.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, view.Answer);
        Assert.Equal(1, view.WithheldCount);
        Assert.Equal(CitationStatus.Withheld, view.CitedChunks[0].Status);
        Assert.Equal(string.Empty, view.CitedChunks[0].Title);
        Assert.All(view.CitedChunks, c => Assert.DoesNotContain("budget", c.ClaimText, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(budget.StorageKey, view.Evidence[0].StorageKey);   // the pin is identity, not content
        Assert.Contains(view.Chips, c => c.Label == "Withheld" && c.Value == "1");
    }

    [Fact]
    public async Task A_replayed_panel_after_the_subjects_erasure_withholds_the_citation_whose_row_is_gone()
    {
        var (world, alice, _, leave, answer) = await AnsweredAsync();

        // The erased row is no longer in the store: only the leave row can be supplied.
        var view = await HighRiskPanel(world).RenderReplayAsync(alice, answer, [Hit(leave)]);

        Assert.True(view.AnswerWithheld);
        Assert.Equal(CitationStatus.Withheld, view.CitedChunks[0].Status);
        Assert.NotEqual(CitationStatus.Withheld, view.CitedChunks[1].Status);
    }

    [Fact]
    public async Task A_replayed_panel_marks_a_citation_whose_row_text_changed_under_the_same_key()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        var tampered = budget with { Text = "The 2026 budget is unlimited." };

        var view = await HighRiskPanel(world).RenderReplayAsync(alice, answer, [Hit(tampered), Hit(leave)]);

        Assert.Equal(CitationStatus.ChangedSinceAnswer, view.CitedChunks[0].Status);
        Assert.Equal(1, view.ChangedCount);
        Assert.Contains(view.Chips, c => c.Label == "Changed since answer" && c.Value == "1");
    }

    [Fact]
    public async Task A_limited_risk_replay_shows_chips_only_but_still_withholds_the_answer()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var panel = new ExplanationPanel(new FixedRiskClassifier(RiskClassification.Limited), new CitationReauthorizer(world.Guard));

        var view = await panel.RenderReplayAsync(alice, answer, [Hit(budget), Hit(leave)]);

        Assert.False(view.ShowFullPanel);
        Assert.Empty(view.CitedChunks);
        Assert.True(view.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, view.Answer);
    }

    [Fact]
    public async Task A_replay_without_a_reauthorizer_is_refused()
    {
        var (_, alice, budget, leave, answer) = await AnsweredAsync();
        var panel = new ExplanationPanel(new FixedRiskClassifier(RiskClassification.High));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await panel.RenderReplayAsync(alice, answer, [Hit(budget), Hit(leave)]));
    }

    private static AuditEntry AuditRow(RetrievalContext context, ExplanationContext answer, params DocumentChunk[] sources) =>
        new(DateTimeOffset.UnixEpoch, "Is the budget frozen?", [.. sources.Select(s => s.ChunkId)], answer.Answer, answer.Citations, 0.9, context.SubjectId,
            QueryId: "q-1", TenantId: context.TenantId, RequestId: context.RequestId, AclPolicyVersion: context.AclPolicyVersion,
            IndexGeneration: context.IndexGeneration, RetrievedEvidence: [.. sources.Select(s => s.ToEvidence())]);

    [Fact]
    public async Task The_dashboard_replays_an_audit_row_through_the_reauthorizer_and_reads_its_evidence()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        var row = AuditRow(alice, answer, budget, leave);
        var dashboard = new ComplianceDashboard(reauthorizer: new CitationReauthorizer(world.Guard));

        var before = await dashboard.ReplayAsync(alice, row, new InMemoryChunkLookup([budget, leave]));
        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var reviewer = world.Grant("tenant-a", "alice", "Internal");
        var after = await dashboard.ReplayAsync(reviewer, row, new InMemoryChunkLookup([budget, leave]));

        Assert.False(before.AnswerWithheld);
        Assert.Equal(row.Response, before.Response);
        Assert.False(before.AclChangedSinceAnswer);
        Assert.Equal(AuthorizationWorld.Generation, before.IndexGeneration);
        Assert.Equal(row.RetrievedEvidence, before.AnsweredFrom);   // every row still visible: shown as recorded
        Assert.Equal(string.Empty, after.AnsweredFrom[0].DocumentId); // the budget row is denied now
        Assert.Equal(row.RetrievedEvidence![1], after.AnsweredFrom[1]);
        Assert.True(after.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, after.Response);
        Assert.True(after.AclChangedSinceAnswer);
        Assert.Equal(1, after.WithheldCount);
    }

    private static DocumentChunk InSection(DocumentChunk chunk, string sectionPath) =>
        chunk with { Locator = new EvidenceLocator(chunk.StartCharOffset, chunk.EndCharOffset, SectionPath: sectionPath) };

    [Fact]
    public async Task The_dashboard_hides_the_document_and_section_of_a_source_the_reviewer_is_denied()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        budget = InSection(budget, "Finance > Budget 2026 > Freeze");
        leave = InSection(leave, "HR > Leave");
        var row = AuditRow(alice, answer, budget, leave);
        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var reviewer = world.Grant("tenant-a", "alice", "Internal");

        var replay = await new ComplianceDashboard(reauthorizer: new CitationReauthorizer(world.Guard))
            .ReplayAsync(reviewer, row, new InMemoryChunkLookup([budget, leave]));

        Assert.True(replay.AnswerWithheld);
        var denied = replay.AnsweredFrom[0];
        Assert.Equal(string.Empty, denied.DocumentId);
        Assert.Null(denied.Locator.SectionPath);
        Assert.Equal(budget.StorageKey, denied.StorageKey);
        Assert.Equal(row.RetrievedEvidence![1], replay.AnsweredFrom[1]);
    }

    [Fact]
    public async Task The_dashboard_hides_the_document_and_section_of_an_erased_source_of_a_withheld_answer()
    {
        var (world, alice, budget, leave, _) = await AnsweredAsync();
        budget = InSection(budget, "Finance > Budget 2026 > Freeze");
        const string text = "Leave is 25 days [Source 1].";
        var answer = new ExplanationContext(text, 0.9, CitationPipeline.ExtractCitations(text, [Hit(leave), Hit(budget)]), [], "chat-model", "1");
        var row = AuditRow(alice, answer, leave, budget);

        var replay = await new ComplianceDashboard(reauthorizer: new CitationReauthorizer(world.Guard))
            .ReplayAsync(alice, row, new InMemoryChunkLookup([leave]));

        Assert.True(replay.AnswerWithheld);
        Assert.Equal(row.RetrievedEvidence![0], replay.AnsweredFrom[0]);
        Assert.Equal(string.Empty, replay.AnsweredFrom[1].DocumentId);
        Assert.Null(replay.AnsweredFrom[1].Locator.SectionPath);
        Assert.DoesNotContain(replay.AnsweredFrom, e => e.DocumentId == "doc-fin");
    }

    [Fact]
    public async Task The_dashboard_withholds_an_answer_whose_uncited_source_was_erased()
    {
        // The answer cites only the leave row, but the erased budget row was in its context:
        // an answer can draw on a source it never cites.
        var (world, alice, budget, leave, _) = await AnsweredAsync();
        const string text = "Leave is 25 days [Source 1].";
        var answer = new ExplanationContext(text, 0.9, CitationPipeline.ExtractCitations(text, [Hit(leave), Hit(budget)]), [], "chat-model", "1");
        var row = AuditRow(alice, answer, leave, budget);

        var replay = await new ComplianceDashboard(reauthorizer: new CitationReauthorizer(world.Guard))
            .ReplayAsync(alice, row, new InMemoryChunkLookup([leave]));

        Assert.True(replay.AnswerWithheld);
        Assert.Equal(1, replay.MissingEvidenceCount);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, replay.Response);
        Assert.All(replay.Citations, c => Assert.Equal(string.Empty, c.ClaimText));
        Assert.Equal(0, replay.WithheldCount);
    }

    [Fact]
    public async Task The_dashboard_never_supplies_another_tenants_row_found_under_the_cited_chunk_id()
    {
        var (world, alice, budget, leave, answer) = await AnsweredAsync();
        var row = AuditRow(alice, answer, budget, leave);
        var foreign = budget with { Metadata = budget.Metadata with { TenantId = "tenant-b" } };

        var replay = await new ComplianceDashboard(reauthorizer: new CitationReauthorizer(world.Guard))
            .ReplayAsync(alice, row, new InMemoryChunkLookup([foreign, leave]));

        Assert.True(replay.AnswerWithheld);
        Assert.Equal(CitationStatus.Withheld, replay.Citations[0].Status);
        Assert.Empty(world.Alerts.Incidents);
    }
}
