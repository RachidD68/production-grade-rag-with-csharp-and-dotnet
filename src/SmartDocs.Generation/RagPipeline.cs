using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.Generation;

/// <summary>The grounded answer plus its sources, citations and telemetry.</summary>
/// <param name="Answer">The generated answer text.</param>
/// <param name="Sources">
/// The sources <em>in context</em>: every chunk placed in the prompt, in
/// <c>[Source N]</c> order — whether or not the answer cited it. The sources the
/// answer actually <em>cited</em> are in <see cref="Citations"/>.
/// </param>
/// <param name="LatencyMs">Wall-clock time of the retrieve → augment → generate run.</param>
/// <param name="Strategy">The retriever's strategy name.</param>
public sealed record RagResponse(
    string Answer,
    IReadOnlyList<RetrievalResult> Sources,
    long LatencyMs,
    string Strategy)
{
    /// <summary>
    /// The sources <em>cited</em>: the parsed <c>[Source N]</c> markers with their
    /// status and evidence pins. Empty unless the pipeline is wrapped with
    /// <see cref="CitationGroundingPipeline"/> (<c>WithCitationGrounding</c>).
    /// </summary>
    public IReadOnlyList<Citation> Citations { get; init; } = [];

    /// <summary>Model id the provider reported for the response (or the requested one); null when unknown.</summary>
    public string? ModelId { get; init; }

    /// <summary>The generation parameters, as <see cref="GenerationOptionsSummary.Describe"/> renders them.</summary>
    public string? GenerationOptions { get; init; }

    /// <summary>
    /// SHA-256 (lowercase hex) of the user-message prompt text sent to the model
    /// (question plus numbered sources). System instructions set through
    /// <see cref="RagPipeline.ChatOptions"/> are not part of it; they are hashed
    /// in <see cref="GenerationOptions"/> (<c>instructionsSha256=</c>).
    /// </summary>
    public string? PromptSha256 { get; init; }

    /// <summary>The audit-log key of this answer, set by <see cref="CitationGroundingPipeline"/>.</summary>
    public string? QueryId { get; init; }

    /// <summary>
    /// The request this answer belongs to (<see cref="RetrievalContext.RequestId"/>), when
    /// the request ran under a retrieval context; null otherwise.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// The index generation the answer was retrieved from: the generation the request was
    /// pinned to (<see cref="RetrievalContext.IndexGeneration"/>), or, when no context pins
    /// one, the <see cref="DocumentMetadata.IndexGeneration"/> stamped on the sources when
    /// they all agree; null otherwise.
    /// </summary>
    public string? IndexGeneration { get; init; }

    /// <summary>
    /// True when <see cref="CitationReauthorizer"/> replaced <see cref="Answer"/> with
    /// <see cref="CitationReauthorizer.WithheldAnswer"/> on a replay, because some of the
    /// evidence is no longer visible to the caller. Always false on a fresh answer.
    /// </summary>
    public bool AnswerWithheld { get; init; }
}

/// <summary>Request stamps shared by <see cref="RagPipeline"/> and <see cref="CitationGroundingPipeline"/>.</summary>
internal static class AnswerStamps
{
    /// <summary>
    /// The one rule for an answer's generation, shared by the one-shot and streaming paths:
    /// the generation the context pins (when it pins a non-empty one), else
    /// <paramref name="stamped"/> (what an inner pipeline already stamped), else the one
    /// generation the sources agree on, else null.
    /// </summary>
    public static string? GenerationOf(
        RetrievalContext? context,
        IReadOnlyList<RetrievalResult> sources,
        string? stamped = null)
    {
        if (context is { IndexGeneration: { Length: > 0 } pinned })
        {
            return pinned;
        }
        if (!string.IsNullOrEmpty(stamped))
        {
            return stamped;
        }
        string? generation = null;
        foreach (var source in sources)
        {
            if (source.Chunk.Metadata.IndexGeneration is not { } stamp
                || (generation is not null && !string.Equals(generation, stamp, StringComparison.Ordinal)))
            {
                return null;
            }
            generation = stamp;
        }
        return generation;
    }
}

/// <summary>A streaming-event variant of <see cref="RagResponse"/>.</summary>
public sealed record RagStreamEvent(
    RagStreamEventKind Kind,
    string? Token = null,
    IReadOnlyList<RetrievalResult>? Sources = null)
{
    /// <summary>On a <see cref="RagStreamEventKind.Citations"/> event: the parsed citations.</summary>
    public IReadOnlyList<Citation>? Citations { get; init; }

    /// <summary>On <see cref="RagStreamEventKind.Done"/>: the model id the provider reported, when known.</summary>
    public string? ModelId { get; init; }

    /// <summary>On <see cref="RagStreamEventKind.Done"/>: the generation-parameter summary.</summary>
    public string? GenerationOptions { get; init; }

    /// <summary>On <see cref="RagStreamEventKind.Done"/>: SHA-256 of the user-message prompt (see <see cref="RagResponse.PromptSha256"/>).</summary>
    public string? PromptSha256 { get; init; }

    /// <summary>On <see cref="RagStreamEventKind.Sources"/> and <see cref="RagStreamEventKind.Done"/>: the retriever's strategy name, when known.</summary>
    public string? Strategy { get; init; }

    /// <summary>On <see cref="RagStreamEventKind.Done"/>: the audit-log key, set by <see cref="CitationGroundingPipeline"/>.</summary>
    public string? QueryId { get; init; }

    /// <summary>
    /// On <see cref="RagStreamEventKind.Citations"/> and <see cref="RagStreamEventKind.Done"/>: the
    /// request the answer was retrieved under (see <see cref="RagResponse.RequestId"/>).
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// On <see cref="RagStreamEventKind.Citations"/> and <see cref="RagStreamEventKind.Done"/>: the
    /// index generation of the answer, by the same rule as <see cref="RagResponse.IndexGeneration"/>.
    /// </summary>
    public string? IndexGeneration { get; init; }
}

/// <summary>
/// Kinds of <see cref="RagStreamEvent"/>. The base contract is <c>Sources</c>,
/// then 0..n <c>Token</c>, then <c>Done</c> (or a terminal <c>Error</c>);
/// <see cref="CitationGroundingPipeline"/> adds one <c>Citations</c> event just
/// before <c>Done</c>.
/// </summary>
public enum RagStreamEventKind
{
    /// <summary>The sources in context, sent before the first token.</summary>
    Sources,

    /// <summary>A chunk of answer text.</summary>
    Token,

    /// <summary>The answer completed.</summary>
    Done,

    /// <summary>A terminal failure; nothing follows.</summary>
    Error,

    /// <summary>The parsed citations (only from <see cref="CitationGroundingPipeline"/>), just before <see cref="Done"/>.</summary>
    Citations,
}

/// <summary>
/// End-to-end retrieval-augmented-generation orchestrator.
/// Three-stage flow: retrieve → augment → generate. Both a one-shot
/// <see cref="AskAsync"/> and a streaming
/// <see cref="AskStreamingAsync"/> are surfaced.
/// </summary>
public sealed partial class RagPipeline : IRagPipeline
{
    // Generic, non-leaking message put on the wire when a stage faults. The
    // real exception is never surfaced to the browser (it could echo a poisoned
    // chunk or internal detail) — it is logged server-side instead (the injected
    // ILogger; the OpenTelemetry pipeline also records it on the active span).
    private const string StreamFailedMessage = "The answer could not be generated. Please try again.";

    private readonly IRetriever _retriever;
    private readonly PromptTemplateEngine _promptEngine;
    private readonly IChatClient _chat;
    private readonly ILogger? _logger;
    private readonly IRetrievalContextAccessor? _contextAccessor;
    public int TopK { get; set; } = 5;

    /// <summary>
    /// Optional generation parameters for every chat request (model id,
    /// temperature, max output tokens, seed, system instructions, ...). Null —
    /// the default — sends none, so the provider's defaults apply. Each request
    /// gets its own <see cref="ChatOptions.Clone"/>, so a middleware that writes
    /// to the options it receives cannot leak into later or concurrent
    /// requests. Reported on each response as <see cref="RagResponse.GenerationOptions"/>
    /// (summarized before the request is sent).
    /// </summary>
    public ChatOptions? ChatOptions { get; set; }

    /// <summary>Create the pipeline.</summary>
    /// <param name="retriever">The retriever.</param>
    /// <param name="promptEngine">Builds the numbered-sources prompt.</param>
    /// <param name="chat">The generation model.</param>
    /// <param name="logger">Optional logger for streaming faults.</param>
    /// <param name="contextAccessor">
    /// Optional ambient retrieval context; when present, each <see cref="RagResponse"/>
    /// carries its <see cref="RagResponse.RequestId"/> and pinned <see cref="RagResponse.IndexGeneration"/>.
    /// </param>
    public RagPipeline(
        IRetriever retriever,
        PromptTemplateEngine promptEngine,
        IChatClient chat,
        ILogger<RagPipeline>? logger = null,
        IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(retriever);
        ArgumentNullException.ThrowIfNull(promptEngine);
        ArgumentNullException.ThrowIfNull(chat);
        _retriever = retriever;
        _promptEngine = promptEngine;
        _chat = chat;
        _logger = logger;
        _contextAccessor = contextAccessor;
    }

    public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var sw = Stopwatch.StartNew();
        var context = _contextAccessor?.Current;
        var retrieved = await _retriever.RetrieveAsync(question, TopK, ct).ConfigureAwait(false);
        var (prompt, used) = _promptEngine.Build(question, retrieved);
        var options = ChatOptions?.Clone();
        var optionsSummary = GenerationOptionsSummary.Describe(options);
        var response = await _chat.GetResponseAsync(prompt, options, ct).ConfigureAwait(false);
        sw.Stop();
        return new RagResponse(
            Answer: response.Text ?? string.Empty,
            Sources: used,
            LatencyMs: sw.ElapsedMilliseconds,
            Strategy: _retriever.Strategy)
        {
            ModelId = response.ModelId ?? RequestedModelId(options),
            GenerationOptions = optionsSummary,
            PromptSha256 = CitationEvidence.Sha256(prompt),
            RequestId = context?.RequestId,
            IndexGeneration = AnswerStamps.GenerationOf(context, used),
        };
    }

    private string? RequestedModelId(ChatOptions? options) =>
        options?.ModelId ?? _chat.GetService<ChatClientMetadata>()?.DefaultModelId;

    public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
        string question,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        // Stage 1+2 — retrieve and augment. A fault here is terminal: surface a
        // single Error event so the client renders a failure state instead of
        // hanging. Cancellation (the browser closed the SSE stream) is NOT an
        // error — it propagates so the in-flight work, and its billing, stop.
        string prompt;
        IReadOnlyList<RetrievalResult> used;
        var prepFailed = false;
        try
        {
            var retrieved = await _retriever.RetrieveAsync(question, TopK, ct).ConfigureAwait(false);
            (prompt, used) = _promptEngine.Build(question, retrieved);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_logger is { } log)
            {
                Log.PrepFailed(log, ex);
            }
            prompt = string.Empty;
            used = Array.Empty<RetrievalResult>();
            prepFailed = true;
        }

        if (prepFailed)
        {
            yield return new RagStreamEvent(RagStreamEventKind.Error, Token: StreamFailedMessage);
            yield break;
        }

        // 1) Sources first so the UI can render citations before the first token.
        yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: used) { Strategy = _retriever.Strategy };

        // Stage 3 — generate. Drive the stream through a manual enumerator so a
        // mid-stream fault becomes a clean Error event rather than a raw
        // exception torn through the SSE writer. (You cannot `yield` inside a
        // `catch`, hence the try/catch around MoveNextAsync with the yield outside.)
        var options = ChatOptions?.Clone();
        var optionsSummary = GenerationOptionsSummary.Describe(options);
        string? modelId = null;
        var stream = _chat.GetStreamingResponseAsync(prompt, options, ct);
        var enumerator = stream.GetAsyncEnumerator(ct);
        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                RagStreamEvent? tokenEvent;
                var faulted = false;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                    ct.ThrowIfCancellationRequested();
                    modelId = enumerator.Current.ModelId ?? modelId;
                    var text = enumerator.Current.Text;
                    tokenEvent = string.IsNullOrEmpty(text)
                        ? null
                        : new RagStreamEvent(RagStreamEventKind.Token, Token: text);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (_logger is { } log)
                    {
                        Log.StreamFaulted(log, ex);
                    }
                    tokenEvent = null;
                    faulted = true;
                }

                // yield lives outside the catch — CS1631 forbids it inside one.
                if (faulted)
                {
                    yield return new RagStreamEvent(RagStreamEventKind.Error, Token: StreamFailedMessage);
                    yield break;
                }

                if (tokenEvent is not null)
                {
                    yield return tokenEvent;
                }
            }
        }

        yield return new RagStreamEvent(RagStreamEventKind.Done)
        {
            ModelId = modelId ?? RequestedModelId(options),
            GenerationOptions = optionsSummary,
            PromptSha256 = CitationEvidence.Sha256(prompt),
            Strategy = _retriever.Strategy,
            RequestId = _contextAccessor?.Current?.RequestId,
            IndexGeneration = AnswerStamps.GenerationOf(_contextAccessor?.Current, used),
        };
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "RAG streaming request failed during retrieve/augment; surfacing a generic error event.")]
        public static partial void PrepFailed(ILogger logger, Exception ex);

        [LoggerMessage(Level = LogLevel.Error, Message = "RAG streaming generation faulted mid-stream; surfacing a generic error event.")]
        public static partial void StreamFaulted(ILogger logger, Exception ex);
    }
}
