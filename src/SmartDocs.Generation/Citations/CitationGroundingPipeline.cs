using System.Runtime.CompilerServices;
using System.Text;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>Who is asking, for the audit log. Every field is optional.</summary>
/// <param name="UserId">The authenticated user id.</param>
/// <param name="TenantId">The caller's tenant.</param>
/// <param name="SubjectId">The data subject the request concerns (GDPR), when different from the user.</param>
public sealed record AuditCaller(string? UserId, string? TenantId = null, string? SubjectId = null);

/// <summary>
/// Supplies the <see cref="AuditCaller"/> for the current request (in ASP.NET
/// Core, typically read from the <c>HttpContext</c> user). Returning null
/// records an anonymous row.
/// </summary>
public interface IAuditCallerAccessor
{
    /// <summary>The caller of the current request, or null when unknown.</summary>
    AuditCaller? GetCaller();
}

/// <summary>Opt-in settings for <see cref="CitationGroundingPipeline"/>. All members are optional.</summary>
public sealed class CitationGroundingOptions
{
    /// <summary>
    /// Verifier that decides Supported/Unsupported. Null leaves every parsed
    /// citation <see cref="CitationStatus.Unverified"/>.
    /// </summary>
    public ICitationVerifier? Verifier { get; init; }

    /// <summary>Audit logger that receives one <see cref="AuditEntry"/> per completed answer. Null disables auditing.</summary>
    public AuditLogger? AuditLogger { get; init; }

    /// <summary>Supplies user/tenant/subject for the audit row. Null records them as null.</summary>
    public IAuditCallerAccessor? Caller { get; init; }

    /// <summary>
    /// The ambient retrieval context. When a request has one, the audit row records its
    /// <see cref="RetrievalContext.RequestId"/>, <see cref="RetrievalContext.AclPolicyVersion"/>
    /// and pinned <see cref="RetrievalContext.IndexGeneration"/>, takes the tenant and the user id
    /// (<see cref="RetrievalContext.SubjectId"/>) from it rather than from <see cref="Caller"/>,
    /// and the response carries the request id and generation. <see cref="Caller"/> still
    /// supplies the GDPR data subject. Null records none of these.
    /// </summary>
    public IRetrievalContextAccessor? ContextAccessor { get; init; }

    /// <summary>Clock for the audit timestamps and latency. Defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Generates the audit key (<see cref="AuditEntry.QueryId"/>). Defaults to a new GUID in <c>N</c> format.</summary>
    public Func<string> QueryIdFactory { get; init; } = static () => Guid.NewGuid().ToString("N");
}

/// <summary>
/// Opt-in decorator that wires <see cref="CitationPipeline"/> and
/// <see cref="AuditLogger"/> into any <see cref="IRagPipeline"/>. After the inner
/// pipeline answers, it parses the <c>[Source N]</c> markers against the
/// sources in context, runs the optional <see cref="ICitationVerifier"/>, puts
/// the result on <see cref="RagResponse.Citations"/> (streaming: a
/// <see cref="RagStreamEventKind.Citations"/> event just before
/// <see cref="RagStreamEventKind.Done"/>), and writes one <see cref="AuditEntry"/>
/// pinning the request, the entitlements digest, the generation and the evidence
/// identity of every source in context (see <see cref="CitationGroundingOptions.ContextAccessor"/>).
/// <para>
/// The audit write is awaited and its failure propagates. For
/// <see cref="AskAsync"/> that is fail closed: an answer the audit log could not
/// record is never returned. Streaming cannot be fail closed: every
/// <see cref="RagStreamEventKind.Token"/> has already reached the client when
/// the row is written on <see cref="RagStreamEventKind.Done"/>, so an audit
/// failure only withholds the <see cref="RagStreamEventKind.Citations"/> and
/// <see cref="RagStreamEventKind.Done"/> events (the exception ends the stream).
/// A streamed answer that ends in <see cref="RagStreamEventKind.Error"/>, or that
/// is cancelled or abandoned by the client before <c>Done</c>, is not audited
/// and gets no citations, although part of it may have been delivered. Where
/// every delivered answer must be logged, use <see cref="AskAsync"/>.
/// </para>
/// <para>
/// Composition: put this decorator <em>outermost</em>, outside any response
/// cache. A cache inside it is fine (each cached replay is parsed and audited
/// under its own query id); a cache outside it would replay the first
/// caller's <see cref="RagResponse.QueryId"/> and citations to later callers
/// with no audit row of their own.
/// </para>
/// </summary>
public sealed class CitationGroundingPipeline : IRagPipeline
{
    /// <summary><see cref="AuditEntry.FaithfulnessMethod"/> when the score is the verifier's supported-citation ratio.</summary>
    public const string VerifierFaithfulnessMethod = "citation-verifier-supported-ratio";

    /// <summary><see cref="AuditEntry.FaithfulnessMethod"/> when no verifier ran (the score of 0 carries no meaning).</summary>
    public const string NotScoredFaithfulnessMethod = "not-scored";

    private readonly IRagPipeline _inner;
    private readonly CitationGroundingOptions _options;

    public CitationGroundingPipeline(IRagPipeline inner, CitationGroundingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _options = options ?? new CitationGroundingOptions();
    }

    /// <inheritdoc />
    public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var clock = _options.TimeProvider;
        var startedUtc = clock.GetUtcNow();
        var started = clock.GetTimestamp();
        var context = _options.ContextAccessor?.Current;

        var response = await _inner.AskAsync(question, ct).ConfigureAwait(false);
        var citations = await GroundAsync(response.Answer, response.Sources, ct).ConfigureAwait(false);
        var queryId = _options.QueryIdFactory();
        var requestId = context?.RequestId ?? response.RequestId;
        var generation = AnswerStamps.GenerationOf(context, response.Sources, response.IndexGeneration);

        await AuditAsync(new AnswerFacts(
            queryId, question, response.Answer, response.Sources, citations, response.Strategy,
            response.ModelId, response.GenerationOptions, response.PromptSha256,
            startedUtc, (long)clock.GetElapsedTime(started).TotalMilliseconds,
            context, requestId, generation), ct).ConfigureAwait(false);

        return response with
        {
            Citations = citations,
            QueryId = queryId,
            RequestId = requestId,
            IndexGeneration = generation,
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
        string question,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var clock = _options.TimeProvider;
        var startedUtc = clock.GetUtcNow();
        var started = clock.GetTimestamp();
        var context = _options.ContextAccessor?.Current;

        IReadOnlyList<RetrievalResult> sources = [];
        string? strategy = null;
        var answer = new StringBuilder();
        await foreach (var ev in _inner.AskStreamingAsync(question, ct).ConfigureAwait(false))
        {
            switch (ev.Kind)
            {
                case RagStreamEventKind.Sources when ev.Sources is not null:
                    sources = ev.Sources;
                    strategy = ev.Strategy ?? strategy;
                    break;
                case RagStreamEventKind.Token when ev.Token is not null:
                    answer.Append(ev.Token);
                    break;
                case RagStreamEventKind.Error:
                    yield return ev;
                    yield break;
                case RagStreamEventKind.Done:
                    var text = answer.ToString();
                    var citations = await GroundAsync(text, sources, ct).ConfigureAwait(false);
                    var queryId = _options.QueryIdFactory();
                    var requestId = context?.RequestId ?? ev.RequestId;
                    var generation = AnswerStamps.GenerationOf(context, sources, ev.IndexGeneration);
                    await AuditAsync(new AnswerFacts(
                        queryId, question, text, sources, citations, ev.Strategy ?? strategy,
                        ev.ModelId, ev.GenerationOptions, ev.PromptSha256,
                        startedUtc, (long)clock.GetElapsedTime(started).TotalMilliseconds,
                        context, requestId, generation), ct).ConfigureAwait(false);
                    yield return new RagStreamEvent(RagStreamEventKind.Citations)
                    {
                        Citations = citations,
                        RequestId = requestId,
                        IndexGeneration = generation,
                    };
                    yield return ev with { QueryId = queryId, RequestId = requestId, IndexGeneration = generation };
                    yield break;
            }

            yield return ev;
        }
    }

    private async Task<IReadOnlyList<Citation>> GroundAsync(
        string answer,
        IReadOnlyList<RetrievalResult> sources,
        CancellationToken ct)
    {
        var parsed = CitationPipeline.ExtractCitations(answer, sources);
        return _options.Verifier is { } verifier
            ? await CitationPipeline.VerifyAsync(parsed, sources, verifier, ct).ConfigureAwait(false)
            : parsed;
    }

    private Task AuditAsync(AnswerFacts facts, CancellationToken ct)
    {
        if (_options.AuditLogger is not { } logger)
        {
            return Task.CompletedTask;
        }

        var caller = _options.Caller?.GetCaller();
        var (score, method) = Faithfulness(facts.Citations);
        var entry = new AuditEntry(
            TimestampUtc: _options.TimeProvider.GetUtcNow(),
            Query: facts.Question,
            RetrievedChunkIds: [.. facts.Sources.Select(s => s.Chunk.ChunkId)],
            Response: facts.Answer,
            Citations: facts.Citations,
            FaithfulnessScore: score,
            UserId: facts.Context?.SubjectId ?? caller?.UserId,
            QueryId: facts.QueryId,
            TenantId: facts.Context?.TenantId ?? caller?.TenantId,
            SubjectId: caller?.SubjectId,
            ModelId: facts.ModelId,
            GenerationOptions: facts.GenerationOptions,
            Strategy: facts.Strategy,
            StartedUtc: facts.StartedUtc,
            LatencyMs: facts.LatencyMs,
            QuerySha256: CitationEvidence.Sha256(facts.Question),
            ResponseSha256: CitationEvidence.Sha256(facts.Answer),
            PromptSha256: facts.PromptSha256,
            RetrievedChunkSha256: [.. facts.Sources.Select(s => CitationEvidence.Sha256(s.Chunk.Text))],
            FaithfulnessMethod: method,
            RequestId: facts.RequestId,
            AclPolicyVersion: facts.Context?.AclPolicyVersion,
            IndexGeneration: facts.IndexGeneration,
            RetrievedEvidence: [.. facts.Sources.Select(s => s.ToEvidence())]);
        return logger.LogAsync(entry, ct);
    }

    // With a verifier: share of all parsed markers (invalid ones included, as
    // they back no claim) that the verifier judged Supported. Without one there
    // is no score to report, and the method says so.
    private (double Score, string Method) Faithfulness(IReadOnlyList<Citation> citations)
    {
        if (_options.Verifier is null)
        {
            return (0, NotScoredFaithfulnessMethod);
        }
        if (citations.Count == 0)
        {
            return (0, VerifierFaithfulnessMethod);
        }
        var supported = citations.Count(c => c.Status == CitationStatus.Supported);
        return ((double)supported / citations.Count, VerifierFaithfulnessMethod);
    }

    private sealed record AnswerFacts(
        string QueryId,
        string Question,
        string Answer,
        IReadOnlyList<RetrievalResult> Sources,
        IReadOnlyList<Citation> Citations,
        string? Strategy,
        string? ModelId,
        string? GenerationOptions,
        string? PromptSha256,
        DateTimeOffset StartedUtc,
        long LatencyMs,
        RetrievalContext? Context,
        string? RequestId,
        string? IndexGeneration);
}

/// <summary>Opt-in registration helpers for <see cref="CitationGroundingPipeline"/>.</summary>
public static class CitationGroundingExtensions
{
    /// <summary>
    /// Wrap <paramref name="inner"/> so every answer carries parsed (and,
    /// with a verifier, verified) citations and, with an audit logger, writes an
    /// <see cref="AuditEntry"/>. Existing callers that do not opt in are unaffected.
    /// </summary>
    public static IRagPipeline WithCitationGrounding(this IRagPipeline inner, CitationGroundingOptions? options = null) =>
        new CitationGroundingPipeline(inner, options);
}
