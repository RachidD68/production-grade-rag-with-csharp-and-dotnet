using System.Text.Json;
using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// §2.3 row Audit: the audit row pins the request (<see cref="AuditEntry.RequestId"/>),
/// the entitlements it was answered under (<see cref="AuditEntry.AclPolicyVersion"/>),
/// the generation it read (<see cref="AuditEntry.IndexGeneration"/>) and the evidence
/// identity of every source in context (<see cref="AuditEntry.RetrievedEvidence"/>).
/// <see cref="AuditEntry.UserId"/> is the authenticated principal
/// (<see cref="RetrievalContext.SubjectId"/>); <see cref="AuditEntry.SubjectId"/> stays the
/// GDPR data subject. <see cref="RagResponse"/> carries the request id and generation.
/// </summary>
public sealed class AuditStampTests
{
    private static DocumentChunk Stamped(string docId, string text, string tenant = "tenant-a", string generation = "g-1") =>
        new(docId + "#0", docId, 0, text, 0, text.Length,
            new DocumentMetadata(docId, "hr", "HR", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "Title " + docId)
            {
                TenantId = tenant,
                DocumentVersion = "sha-00000000000000aa",
                IndexGeneration = generation,
            });

    private static RagPipeline Pipeline(IRetrievalContextAccessor? accessor, params DocumentChunk[] chunks) =>
        new(new StubRetriever([.. chunks.Select(c => new RetrievalResult(c, 0.9))]),
            new PromptTemplateEngine(new TokenCounter()),
            new FixedChat("Leave is 25 days [Source 1]."),
            logger: null,
            contextAccessor: accessor);

    private static (CitationGroundingOptions Options, Func<AuditEntry?> Logged) Grounding(
        IRetrievalContextAccessor? accessor, AuditCaller? caller = null)
    {
        AuditEntry? logged = null;
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(e => { logged = e; return Task.CompletedTask; }),
            Caller = caller is null ? null : new FixedCaller(caller),
            ContextAccessor = accessor,
            QueryIdFactory = () => "q-1",
        };
        return (options, () => logged);
    }

    [Fact]
    public async Task Audit_row_pins_the_request_the_entitlements_the_generation_and_the_evidence()
    {
        var accessor = new AmbientRetrievalContextAccessor();
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", subject: "alice", generation: "g-1", requestId: "req-42");
        var leave = Stamped("hr-leave", "Employees get 25 days.");
        var (options, logged) = Grounding(accessor, new AuditCaller("ignored-user", TenantId: "ignored-tenant", SubjectId: "data-subject-7"));

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        await Pipeline(null, leave).WithCitationGrounding(options).AskAsync("How many days?");

        var row = logged();
        Assert.NotNull(row);
        Assert.Equal("req-42", row.RequestId);
        Assert.Equal(ctx.AclPolicyVersion, row.AclPolicyVersion);
        Assert.Equal("g-1", row.IndexGeneration);
        Assert.Equal("tenant-a", row.TenantId);
        Assert.Equal("alice", row.UserId);              // the principal, from the context
        Assert.Equal("data-subject-7", row.SubjectId);  // the GDPR data subject, from the caller
        Assert.Equal([leave.ToEvidence()], row.RetrievedEvidence!);
    }

    [Fact]
    public async Task RagResponse_carries_the_request_id_and_generation_of_the_pinned_context()
    {
        var accessor = new AmbientRetrievalContextAccessor();
        var ctx = AuthorizationFixtures.Context(generation: "g-1", requestId: "req-42");

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        var bare = await Pipeline(accessor, Stamped("a", "alpha")).AskAsync("q?");
        var grounded = await Pipeline(null, Stamped("a", "alpha")).WithCitationGrounding(Grounding(accessor).Options).AskAsync("q?");

        Assert.Equal("req-42", bare.RequestId);
        Assert.Equal("g-1", bare.IndexGeneration);
        Assert.Equal("req-42", grounded.RequestId);
        Assert.Equal("g-1", grounded.IndexGeneration);
    }

    [Fact]
    public async Task Without_a_context_the_generation_comes_from_the_sources_when_they_agree()
    {
        var one = await Pipeline(null, Stamped("a", "alpha", generation: "g-3"), Stamped("b", "beta", generation: "g-3")).AskAsync("q?");
        var mixed = await Pipeline(null, Stamped("a", "alpha", generation: "g-3"), Stamped("b", "beta", generation: "g-4")).AskAsync("q?");

        Assert.Null(one.RequestId);
        Assert.Equal("g-3", one.IndexGeneration);
        Assert.Null(mixed.IndexGeneration);
    }

    [Fact]
    public async Task Without_a_context_the_row_keeps_the_callers_identity_and_still_pins_the_evidence()
    {
        var leave = Stamped("hr-leave", "Employees get 25 days.");
        var (options, logged) = Grounding(accessor: null, new AuditCaller("bob", TenantId: "tenant-a"));

        await Pipeline(null, leave).WithCitationGrounding(options).AskAsync("q?");

        var row = logged()!;
        Assert.Equal("bob", row.UserId);
        Assert.Equal("tenant-a", row.TenantId);
        Assert.Null(row.RequestId);
        Assert.Null(row.AclPolicyVersion);
        Assert.Equal("g-1", row.IndexGeneration);
        Assert.Equal([leave.ToEvidence()], row.RetrievedEvidence!);
    }

    [Fact]
    public async Task Streaming_audit_row_carries_the_same_stamps()
    {
        var accessor = new AmbientRetrievalContextAccessor();
        var ctx = AuthorizationFixtures.Context(subject: "alice", generation: "g-1", requestId: "req-s");
        var leave = Stamped("hr-leave", "Employees get 25 days.");
        var (options, logged) = Grounding(accessor);

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        await foreach (var _ in Pipeline(null, leave).WithCitationGrounding(options).AskStreamingAsync("q?"))
        {
        }

        var row = logged()!;
        Assert.Equal("req-s", row.RequestId);
        Assert.Equal("alice", row.UserId);
        Assert.Equal("g-1", row.IndexGeneration);
        Assert.Equal(ctx.AclPolicyVersion, row.AclPolicyVersion);
        Assert.Equal([leave.ToEvidence()], row.RetrievedEvidence!);
    }

    [Fact]
    public async Task One_shot_and_streaming_use_the_same_generation_rule_when_the_context_pins_none()
    {
        var accessor = new AmbientRetrievalContextAccessor();
        var ctx = AuthorizationFixtures.Context(requestId: "req-u") with { IndexGeneration = null! };
        var leave = Stamped("hr-leave", "Employees get 25 days.", generation: "g-5");
        var (oneShot, oneShotRow) = Grounding(accessor);
        var (streaming, streamingRow) = Grounding(accessor);

        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);
        var bare = await Pipeline(accessor, leave).AskAsync("q?");
        var response = await Pipeline(null, leave).WithCitationGrounding(oneShot).AskAsync("q?");
        await foreach (var _ in Pipeline(null, leave).WithCitationGrounding(streaming).AskStreamingAsync("q?"))
        {
        }

        Assert.Equal("g-5", bare.IndexGeneration);
        Assert.Equal("g-5", response.IndexGeneration);
        Assert.Equal("g-5", oneShotRow()!.IndexGeneration);
        Assert.Equal("g-5", streamingRow()!.IndexGeneration);
        Assert.Equal("req-u", streamingRow()!.RequestId);
    }

    [Fact]
    public async Task AuditLogger_raw_overload_pins_the_retrieved_evidence()
    {
        AuditEntry? captured = null;
        var logger = new AuditLogger(e => { captured = e; return Task.CompletedTask; });
        var source = new RetrievalResult(Stamped("a", "alpha"), 0.9);

        await logger.LogAsync("q?", [source], "Alpha [Source 1].", [], faithfulnessScore: 0);

        Assert.Equal([source.ToEvidence()], captured!.RetrievedEvidence!);
    }

    [Fact]
    public void AuditEntry_round_trips_the_new_fields_and_reads_a_pre_lot3_row()
    {
        var evidence = Stamped("a", "alpha").ToEvidence();
        var entry = new AuditEntry(
            DateTimeOffset.UnixEpoch, "q", ["a#0"], "r", [], 0.0, "alice",
            QueryId: "q-1", TenantId: "tenant-a",
            RequestId: "req-1", AclPolicyVersion: "acl:0123456789abcdef", IndexGeneration: "g-1",
            RetrievedEvidence: [evidence]);

        var back = JsonSerializer.Deserialize<AuditEntry>(JsonSerializer.Serialize(entry))!;
        var legacy = JsonSerializer.Deserialize<AuditEntry>(
            """{"TimestampUtc":"2026-01-01T00:00:00+00:00","Query":"q","RetrievedChunkIds":["a#0"],"Response":"r","Citations":[],"FaithfulnessScore":0,"UserId":null}""")!;

        Assert.Equal("req-1", back.RequestId);
        Assert.Equal("acl:0123456789abcdef", back.AclPolicyVersion);
        Assert.Equal("g-1", back.IndexGeneration);
        Assert.Equal([evidence], back.RetrievedEvidence!);
        Assert.Null(legacy.RequestId);
        Assert.Null(legacy.RetrievedEvidence);
    }

    private sealed class StubRetriever(IReadOnlyList<RetrievalResult> hits) : IRetriever
    {
        public string Strategy => "stub";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RetrievalResult>>([.. hits.Take(topK)]);
    }

    private sealed class FixedCaller(AuditCaller caller) : IAuditCallerAccessor
    {
        public AuditCaller? GetCaller() => caller;
    }

    private sealed class FixedChat(string reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { ModelId = "m" });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply) { ModelId = "m" };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
