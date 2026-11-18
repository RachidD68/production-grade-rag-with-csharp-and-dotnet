using Microsoft.Extensions.AI;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;
using SmartDocs.Generation.Citations;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// The opt-in wiring of <see cref="CitationPipeline"/> + <see cref="AuditLogger"/>
/// into the RAG pipeline, and the replay metadata the pipeline now reports
/// (model id, generation options, prompt hash).
/// </summary>
public sealed class CitationGroundingPipelineTests
{
    private static DocumentChunk Chunk(string docId, string text, int index = 0) =>
        new(docId + "#" + index, docId, index, text, 0, text.Length,
            new DocumentMetadata(docId, "hr", "HR", "x", "Internal", "Policy", 2026, "x",
                new DateOnly(2026, 1, 1), "Title " + docId));

    private static RagPipeline Pipeline(IChatClient chat, params DocumentChunk[] chunks) =>
        new(new StubRetriever([.. chunks.Select(c => new RetrievalResult(c, 0.9))]),
            new PromptTemplateEngine(new TokenCounter()),
            chat);

    [Fact]
    public async Task RagPipeline_reports_model_id_generation_options_and_prompt_hash()
    {
        var chat = new RecordingChatClient("20 days [Source 1].", modelId: "judge-free-model-1");
        var pipeline = Pipeline(chat, Chunk("hr-vac", "20 paid vacation days."));
        pipeline.ChatOptions = new ChatOptions { Temperature = 0.2f, MaxOutputTokens = 300, Seed = 7 };

        var response = await pipeline.AskAsync("How many vacation days?");

        Assert.NotNull(chat.LastOptions);
        Assert.Equal(0.2f, chat.LastOptions.Temperature);
        Assert.Equal("judge-free-model-1", response.ModelId);
        Assert.Equal("temperature=0.2;maxOutputTokens=300;seed=7", response.GenerationOptions);
        Assert.Equal(CitationEvidence.Sha256(chat.LastPrompt!), response.PromptSha256);
        Assert.Empty(response.Citations); // the bare pipeline does not parse citations
    }

    [Fact]
    public async Task RagPipeline_sends_each_request_its_own_copy_of_the_chat_options()
    {
        // A middleware that writes to the options it receives must not leak into
        // the shared RagPipeline.ChatOptions seen by every later request.
        var chat = new RecordingChatClient("ok", modelId: "m") { MutateOptions = o => o.Temperature = 1.5f };
        var pipeline = Pipeline(chat, Chunk("a", "alpha"));
        pipeline.ChatOptions = new ChatOptions { Temperature = 0.2f };

        await pipeline.AskAsync("q?");
        await foreach (var _ in pipeline.AskStreamingAsync("q?"))
        {
        }

        Assert.NotSame(pipeline.ChatOptions, chat.LastOptions);
        Assert.Equal(0.2f, pipeline.ChatOptions.Temperature);
    }

    [Fact]
    public async Task RagPipeline_reports_system_instructions_in_the_generation_options()
    {
        // PromptSha256 covers the user prompt only; the system instructions the
        // model also receives must be accounted for in the replay summary.
        var chat = new RecordingChatClient("ok", modelId: "m");
        var pipeline = Pipeline(chat, Chunk("a", "alpha"));
        pipeline.ChatOptions = new ChatOptions { Instructions = "Answer in French." };

        var response = await pipeline.AskAsync("q?");

        Assert.Equal("instructionsSha256=" + CitationEvidence.Sha256("Answer in French."), response.GenerationOptions);
    }

    [Fact]
    public async Task Streaming_grounding_records_the_retrieval_strategy()
    {
        var inner = Pipeline(new RecordingChatClient("x [Source 1].", "m"), Chunk("a", "x"));
        AuditEntry? logged = null;
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(e => { logged = e; return Task.CompletedTask; }),
        };

        await foreach (var _ in inner.WithCitationGrounding(options).AskStreamingAsync("q?"))
        {
        }

        Assert.NotNull(logged);
        Assert.Equal("stub", logged.Strategy);
    }

    [Fact]
    public async Task RagPipeline_without_options_reports_provider_defaults()
    {
        var chat = new RecordingChatClient("ok", modelId: null);
        var pipeline = Pipeline(chat, Chunk("a", "alpha"));

        var response = await pipeline.AskAsync("q?");

        Assert.Null(chat.LastOptions);
        Assert.Null(response.ModelId);
        Assert.Equal(GenerationOptionsSummary.ProviderDefaults, response.GenerationOptions);
    }

    [Fact]
    public async Task Grounding_separates_sources_in_context_from_sources_cited()
    {
        var chat = new RecordingChatClient("Vacation is 20 days [Source 2].", modelId: "m");
        var inner = Pipeline(chat, Chunk("hr-sick", "Unlimited sick leave."), Chunk("hr-vac", "20 paid vacation days."));

        var response = await inner.WithCitationGrounding().AskAsync("How many vacation days?");

        Assert.Equal(2, response.Sources.Count);              // in context
        var cited = Assert.Single(response.Citations);        // actually cited
        Assert.Equal("hr-vac#0", cited.ChunkId);
        Assert.Equal(2, cited.SourceIndex);
        Assert.Equal(CitationStatus.Unverified, cited.Status); // no verifier configured
        Assert.Equal(CitationEvidence.Sha256("20 paid vacation days."), cited.ContentSha256);
    }

    [Fact]
    public async Task Grounding_writes_an_audit_entry_with_replay_fields()
    {
        var chat = new RecordingChatClient("Vacation is 20 days [Source 1]. Odd [Source 9].", modelId: "gen-model");
        var inner = Pipeline(chat, Chunk("hr-vac", "20 paid vacation days."));
        inner.ChatOptions = new ChatOptions { Temperature = 0f };
        AuditEntry? logged = null;
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(e => { logged = e; return Task.CompletedTask; }),
            Verifier = new FixedVerifier(CitationStatus.Supported),
            Caller = new FixedCaller(new AuditCaller("alice", TenantId: "contoso", SubjectId: "subj-1")),
            QueryIdFactory = () => "q-42",
        };

        var response = await inner.WithCitationGrounding(options).AskAsync("How many vacation days?");

        Assert.NotNull(logged);
        Assert.Equal("q-42", logged.QueryId);
        Assert.Equal("q-42", response.QueryId);
        Assert.Equal("alice", logged.UserId);
        Assert.Equal("contoso", logged.TenantId);
        Assert.Equal("subj-1", logged.SubjectId);
        Assert.Equal("gen-model", logged.ModelId);
        Assert.Equal("temperature=0", logged.GenerationOptions);
        Assert.Equal("stub", logged.Strategy);
        Assert.NotNull(logged.LatencyMs);
        Assert.Equal(CitationEvidence.Sha256("How many vacation days?"), logged.QuerySha256);
        Assert.Equal(CitationEvidence.Sha256(response.Answer), logged.ResponseSha256);
        Assert.Equal(response.PromptSha256, logged.PromptSha256);
        Assert.Equal(["hr-vac#0"], logged.RetrievedChunkIds);
        Assert.Equal([CitationEvidence.Sha256("20 paid vacation days.")], logged.RetrievedChunkSha256!);
        Assert.Equal(2, logged.Citations.Count);
        Assert.Equal(CitationStatus.Supported, logged.Citations[0].Status);
        Assert.Equal(CitationStatus.InvalidMarker, logged.Citations[1].Status);
        Assert.Equal(0.5, logged.FaithfulnessScore);
        Assert.Equal(CitationGroundingPipeline.VerifierFaithfulnessMethod, logged.FaithfulnessMethod);
    }

    [Fact]
    public async Task Grounding_without_verifier_does_not_claim_a_faithfulness_score()
    {
        AuditEntry? logged = null;
        var inner = Pipeline(new RecordingChatClient("x [Source 1].", "m"), Chunk("a", "x"));
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(e => { logged = e; return Task.CompletedTask; }),
        };

        await inner.WithCitationGrounding(options).AskAsync("q?");

        Assert.NotNull(logged);
        Assert.Equal(0, logged.FaithfulnessScore);
        Assert.Equal(CitationGroundingPipeline.NotScoredFaithfulnessMethod, logged.FaithfulnessMethod);
        Assert.Null(logged.TenantId);
        Assert.Null(logged.UserId);
    }

    [Fact]
    public async Task Streaming_grounding_emits_citations_before_done_and_audits()
    {
        var chat = new RecordingChatClient("Vacation is 20 days [Source 1].", modelId: "stream-model");
        var inner = Pipeline(chat, Chunk("hr-vac", "20 paid vacation days."));
        AuditEntry? logged = null;
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(e => { logged = e; return Task.CompletedTask; }),
            QueryIdFactory = () => "q-s",
        };

        var events = new List<RagStreamEvent>();
        await foreach (var ev in inner.WithCitationGrounding(options).AskStreamingAsync("How many?"))
        {
            events.Add(ev);
        }

        Assert.Equal(RagStreamEventKind.Sources, events[0].Kind);
        Assert.Equal(RagStreamEventKind.Citations, events[^2].Kind);
        Assert.Equal("hr-vac#0", Assert.Single(events[^2].Citations!).ChunkId);
        Assert.Equal(RagStreamEventKind.Done, events[^1].Kind);
        Assert.Equal("q-s", events[^1].QueryId);
        Assert.Equal("stream-model", events[^1].ModelId);
        Assert.NotNull(logged);
        Assert.Equal("Vacation is 20 days [Source 1].", logged.Response);
        Assert.Equal("stream-model", logged.ModelId);
    }

    [Fact]
    public async Task Streaming_grounding_does_not_audit_a_failed_answer()
    {
        var inner = new ErroringPipeline();
        var audited = false;
        var options = new CitationGroundingOptions
        {
            AuditLogger = new AuditLogger(_ => { audited = true; return Task.CompletedTask; }),
        };

        var events = new List<RagStreamEvent>();
        await foreach (var ev in inner.WithCitationGrounding(options).AskStreamingAsync("q?"))
        {
            events.Add(ev);
        }

        Assert.Equal(RagStreamEventKind.Error, events[^1].Kind);
        Assert.DoesNotContain(events, e => e.Kind == RagStreamEventKind.Citations);
        Assert.False(audited);
    }

    [Fact]
    public async Task AuditLogger_LogAsync_records_content_hashes()
    {
        AuditEntry? captured = null;
        var logger = new AuditLogger(e => { captured = e; return Task.CompletedTask; });
        var source = new RetrievalResult(Chunk("a", "alpha"), 0.9);

        await logger.LogAsync("what?", [source], "Alpha [Source 1].",
            CitationPipeline.ExtractCitations("Alpha [Source 1].", [source]), faithfulnessScore: 1.0);

        Assert.NotNull(captured);
        Assert.Equal(CitationEvidence.Sha256("what?"), captured.QuerySha256);
        Assert.Equal(CitationEvidence.Sha256("Alpha [Source 1]."), captured.ResponseSha256);
        Assert.Equal([CitationEvidence.Sha256("alpha")], captured.RetrievedChunkSha256!);
        Assert.Equal(CitationEvidence.Sha256("alpha"), captured.Citations[0].ContentSha256);
    }

    [Fact]
    public void AuditEntry_round_trips_through_the_jsonl_shape()
    {
        var entry = new AuditEntry(
            DateTimeOffset.UnixEpoch, "q", ["a#0"], "r",
            [new Citation("c", 1, "a#0", "a", "T", CitationStatus.Unverified, ContentSha256: "ab")],
            0.0, null, QueryId: "q-1", TenantId: "t", ModelId: "m", LatencyMs: 12);

        var json = System.Text.Json.JsonSerializer.Serialize(entry);
        var back = System.Text.Json.JsonSerializer.Deserialize<AuditEntry>(json)!;

        Assert.Equal("q-1", back.QueryId);
        Assert.Equal("t", back.TenantId);
        Assert.Equal(12, back.LatencyMs);
        Assert.Equal("ab", back.Citations[0].ContentSha256);
    }

    private sealed class StubRetriever(IReadOnlyList<RetrievalResult> hits) : IRetriever
    {
        public string Strategy => "stub";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RetrievalResult>>([.. hits.Take(topK)]);
    }

    private sealed class FixedVerifier(CitationStatus verdict) : ICitationVerifier
    {
        public ValueTask<CitationStatus> VerifyAsync(string claimText, RetrievalResult source, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(verdict);
    }

    private sealed class FixedCaller(AuditCaller caller) : IAuditCallerAccessor
    {
        public AuditCaller? GetCaller() => caller;
    }

    private sealed class ErroringPipeline : IRagPipeline
    {
        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
            => throw new InvalidOperationException("not used");

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: []);
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: "partial [Source 1]");
            yield return new RagStreamEvent(RagStreamEventKind.Error, Token: "failed");
        }
    }

    /// <summary>Chat client that records the prompt/options and reports a model id.</summary>
    private sealed class RecordingChatClient(string reply, string? modelId) : IChatClient
    {
        public string? LastPrompt { get; private set; }

        public ChatOptions? LastOptions { get; private set; }

        /// <summary>Optional write to the received options, as a misbehaving middleware would.</summary>
        public Action<ChatOptions>? MutateOptions { get; init; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastPrompt = string.Join("\n", messages.Select(m => m.Text));
            LastOptions = options;
            if (options is not null)
            {
                MutateOptions?.Invoke(options);
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)) { ModelId = modelId });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastPrompt = string.Join("\n", messages.Select(m => m.Text));
            LastOptions = options;
            if (options is not null)
            {
                MutateOptions?.Invoke(options);
            }
            await Task.Yield();
            var half = reply.Length / 2;
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply[..half]) { ModelId = modelId };
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply[half..]) { ModelId = modelId };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
