using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// Boundary <see cref="DisclosureBoundary.Citation"/>: a <em>replayed</em> answer
/// (explanation panel, audit replay, conversation history) is reauthorized through
/// <see cref="CitationReauthorizer"/> under the current entitlements. A citation the
/// caller may no longer see becomes <see cref="CitationStatus.Withheld"/>, with its
/// claim text and title blanked, and its source leaves the replayed response.
/// A fresh answer needs no guard call: it cites only the sources it was given.
/// </summary>
public sealed class CitationBoundaryTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static RagResponse Answer(string text, params DocumentChunk[] sources)
    {
        IReadOnlyList<RetrievalResult> hits = [.. sources.Select(c => Hit(c))];
        return new RagResponse(text, hits, 3, "dense") { Citations = CitationPipeline.ExtractCitations(text, hits) };
    }

    [Fact]
    public async Task A_replay_before_revocation_keeps_every_citation_and_source()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("The budget is frozen [Source 1]. Leave is 25 days [Source 2].", budget, leave);

        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer);

        Assert.Equal(answer.Citations, replay.Citations);
        Assert.Equal(answer.Sources, replay.Sources);
        Assert.Equal(answer.Answer, replay.Answer);
        Assert.False(replay.AnswerWithheld);
    }

    [Fact]
    public async Task A_replay_after_revocation_withholds_the_revoked_citation_and_blanks_its_text_and_title()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("The budget is frozen [Source 1]. Leave is 25 days [Source 2].", budget, leave);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer);

        var withheld = replay.Citations[0];
        Assert.Equal(CitationStatus.Withheld, withheld.Status);
        Assert.Equal("WITHHELD", withheld.Confidence);
        Assert.Equal(string.Empty, withheld.ClaimText);
        Assert.Equal(string.Empty, withheld.Title);
        Assert.Equal(answer.Citations[0].Evidence, withheld.Evidence);   // the pin survives: it is identity, not content
        Assert.Equal(answer.Citations[1] with { ClaimText = string.Empty }, replay.Citations[1]);
        Assert.Equal(leave.ChunkId, Assert.Single(replay.Sources).Chunk.ChunkId);
    }

    [Fact]
    public async Task A_replay_after_revocation_withholds_the_answer_text_that_carries_the_revoked_claim()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("The budget is frozen [Source 1]. Leave is 25 days [Source 2].", budget, leave);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer);

        Assert.True(replay.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, replay.Answer);
        Assert.DoesNotContain("budget", replay.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.All(replay.Citations, c => Assert.DoesNotContain("budget", c.ClaimText, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_denied_source_that_was_never_cited_still_withholds_the_answer()
    {
        // The answer may draw on a source without citing it: a denial anywhere in the
        // replayed sources fails closed on the answer text.
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("Leave is 25 days while the budget is frozen [Source 2].", budget, leave);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var reauthorizer = new CitationReauthorizer(world.Guard);
        var citations = await reauthorizer.ReauthorizeAsync(ctx, answer.Citations, answer.Sources);
        var replay = await reauthorizer.ReauthorizeAsync(ctx, answer);

        Assert.Equal(0, citations.WithheldCount);
        Assert.True(citations.AnyDenied);
        Assert.Equal(string.Empty, Assert.Single(citations.Citations).ClaimText);
        Assert.True(replay.AnswerWithheld);
        Assert.Equal(CitationReauthorizer.WithheldAnswer, replay.Answer);
        Assert.Equal(CitationStatus.Unverified, Assert.Single(replay.Citations).Status);
    }

    [Fact]
    public async Task A_permitted_row_whose_text_changed_under_the_same_key_is_changed_since_answer()
    {
        // The storage key matches, but the content hash the citation pinned does not:
        // the row is not the evidence the answer saw.
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("Leave is 25 days [Source 1].", leave);
        var rewritten = leave with { Text = "Employees get 30 days." };

        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer.Citations, [Hit(rewritten)]);

        var citation = Assert.Single(replay.Citations);
        Assert.Equal(leave.StorageKey, rewritten.StorageKey);
        Assert.Equal(CitationStatus.ChangedSinceAnswer, citation.Status);
        Assert.Equal(answer.Citations[0].ClaimText, citation.ClaimText);
        Assert.False(replay.AnyDenied);
    }

    [Fact]
    public async Task A_permitted_row_with_the_pinned_text_keeps_the_citation_status()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("Leave is 25 days [Source 1].", leave);

        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer.Citations, [Hit(leave)]);

        Assert.Equal(answer.Citations, replay.Citations);
    }

    [Fact]
    public async Task A_sentence_citing_a_permitted_and_a_withheld_source_loses_its_claim_text_on_both()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("The budget is frozen and leave is 25 days [Source 1] [Source 2]. Odd [Source 9].", budget, leave);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer.Citations, answer.Sources);

        Assert.True(replay.AnyDenied);
        Assert.All(replay.Citations, c => Assert.Equal(string.Empty, c.ClaimText));
        Assert.Equal(
            [CitationStatus.Withheld, CitationStatus.Unverified, CitationStatus.InvalidMarker],
            replay.Citations.Select(c => c.Status));
    }

    [Fact]
    public async Task The_citation_replay_reports_the_denial_and_the_changed_entitlements()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var answer = Answer("Frozen [Source 1].", budget);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer.Citations, answer.Sources);

        Assert.True(replay.AnyWithheld);
        Assert.Equal(1, replay.WithheldCount);
        Assert.Empty(replay.Sources);
        Assert.True(replay.Disclosure.EntitlementsChanged);
        Assert.Equal(DenialReason.GroupNotGranted, Assert.Single(replay.Disclosure.Denied).Reason);
    }

    [Fact]
    public async Task A_revoked_citation_is_served_inside_the_TTL_and_withheld_after_it()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var world = new AuthorizationWorld(Ttl, time);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var answer = Answer("Frozen [Source 1].", budget);
        var reauthorizer = new CitationReauthorizer(world.Guard);
        Assert.Equal(CitationStatus.Unverified, Assert.Single((await reauthorizer.ReauthorizeAsync(ctx, answer)).Citations).Status);

        world.Entitlements.Revoke("tenant-a", "alice", "finance");

        time.Advance(Ttl - TimeSpan.FromSeconds(1));
        Assert.Equal(CitationStatus.Unverified, Assert.Single((await reauthorizer.ReauthorizeAsync(ctx, answer)).Citations).Status);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(CitationStatus.Withheld, Assert.Single((await reauthorizer.ReauthorizeAsync(ctx, answer)).Citations).Status);
    }

    [Fact]
    public async Task Another_tenants_chunk_with_the_same_document_id_is_withheld()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice");
        var foreign = await world.PublishAsync("tenant-b", "doc-1", "Tenant B salary bands.", Axis(0));
        var answer = Answer("Bands [Source 1].", foreign);

        var replay = await new CitationReauthorizer(world.Guard).ReauthorizeAsync(ctx, answer);

        Assert.Equal(CitationStatus.Withheld, Assert.Single(replay.Citations).Status);
        Assert.Empty(replay.Sources);
    }

    [Fact]
    public async Task A_citation_whose_evidence_is_not_supplied_is_withheld_without_reaching_the_guard()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("25 days [Source 1].", leave);
        var guard = new RecordingGuard(world.Guard);

        var replay = await new CitationReauthorizer(guard).ReauthorizeAsync(ctx, answer.Citations, evidence: []);

        Assert.Equal(CitationStatus.Withheld, Assert.Single(replay.Citations).Status);
        Assert.All(guard.Calls, call => Assert.Empty(call.Candidates));
    }

    [Fact]
    public async Task Replay_authorizes_at_the_citation_boundary_and_leaves_invalid_markers_alone()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice");
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("25 days [Source 1]. Odd [Source 9].", leave);
        var guard = new RecordingGuard(world.Guard);

        var replay = await new CitationReauthorizer(guard).ReauthorizeAsync(ctx, answer);

        var call = Assert.Single(guard.Calls);
        Assert.Equal(DisclosureBoundary.Citation, call.Boundary);
        Assert.Same(ctx, call.Context);
        Assert.Equal(CitationStatus.InvalidMarker, replay.Citations[1].Status);
        Assert.Equal(answer.Citations[1], replay.Citations[1]);
    }

    [Fact]
    public async Task Replay_without_an_ambient_context_is_refused()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var leave = await world.PublishAsync("tenant-a", "doc-hr", "Employees get 25 days.", Axis(1));
        var answer = Answer("25 days [Source 1].", leave);
        var reauthorizer = new CitationReauthorizer(world.Guard, world.Accessor);

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await reauthorizer.ReauthorizeAsync(answer));

        Assert.Contains("Citation", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_reads_the_ambient_context_when_none_is_passed()
    {
        var world = new AuthorizationWorld(TimeSpan.Zero);
        var ctx = world.Grant("tenant-a", "alice", "Internal", "finance");
        var budget = await world.PublishAsync("tenant-a", "doc-fin", "The 2026 budget is frozen.", Axis(0), group: "finance");
        var answer = Answer("Frozen [Source 1].", budget);
        world.Entitlements.Revoke("tenant-a", "alice", "finance");
        var reauthorizer = new CitationReauthorizer(world.Guard, world.Accessor);

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        var replay = await reauthorizer.ReauthorizeAsync(answer);

        Assert.Equal(CitationStatus.Withheld, Assert.Single(replay.Citations).Status);
    }

    [Fact]
    public void Withheld_label_round_trips()
    {
        Assert.Equal("WITHHELD", CitationStatus.Withheld.ToLabel());
        Assert.Equal(CitationStatus.Withheld, CitationStatusLabels.Parse("withheld"));
    }

    [Fact]
    public async Task A_withheld_citation_is_never_sent_to_the_verifier()
    {
        var withheld = new Citation(string.Empty, 1, "a#0", "a", string.Empty, CitationStatus.Withheld, ContentSha256: "ab");
        var chunk = new DocumentChunk("a#0", "a", 0, "x", 0, 1,
            new DocumentMetadata("a", "x", "x", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "T"));
        var verifier = new ThrowingVerifier();

        var verified = await CitationPipeline.VerifyAsync([withheld], [Hit(chunk)], verifier);

        Assert.Equal(CitationStatus.Withheld, Assert.Single(verified).Status);
    }

    private sealed class ThrowingVerifier : ICitationVerifier
    {
        public ValueTask<CitationStatus> VerifyAsync(string claimText, RetrievalResult source, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A withheld citation must not be judged.");
    }

    private sealed class RecordingGuard(IDisclosureGuard inner) : IDisclosureGuard
    {
        public List<(DisclosureBoundary Boundary, RetrievalContext Context, IReadOnlyList<RetrievalResult> Candidates)> Calls { get; } = [];

        public ValueTask<DisclosureResult> AuthorizeAsync(
            DisclosureBoundary boundary,
            RetrievalContext context,
            IReadOnlyList<RetrievalResult> candidates,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((boundary, context, candidates));
            return inner.AuthorizeAsync(boundary, context, candidates, cancellationToken);
        }
    }
}
