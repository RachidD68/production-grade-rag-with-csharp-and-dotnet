using System.Text.Json;
using SmartDocs.Core.Documents;

namespace SmartDocs.Generation.Citations;

/// <summary>
/// One row of the EU AI Act / GDPR audit log. The first seven fields are the
/// first-edition shape; everything after <paramref name="UserId"/> is optional
/// and null when the writer could not provide it.
/// </summary>
/// <param name="TimestampUtc">When the row was written.</param>
/// <param name="Query">The user's question, verbatim.</param>
/// <param name="RetrievedChunkIds">Ids of the sources placed in the prompt context, in <c>[Source N]</c> order.</param>
/// <param name="Response">The answer text, verbatim.</param>
/// <param name="Citations">The parsed citations with their status and evidence pins.</param>
/// <param name="FaithfulnessScore">Faithfulness score; see <paramref name="FaithfulnessMethod"/> for how it was obtained.</param>
/// <param name="UserId">
/// The authenticated principal, when known. With a retrieval context this is
/// <see cref="Core.Authorization.RetrievalContext.SubjectId"/> (the OIDC <c>sub</c>), not the
/// GDPR data subject, which is <paramref name="SubjectId"/>.
/// </param>
/// <param name="QueryId">Key of this row (what <c>IAuditRecordStore.GetAsync</c> looks up).</param>
/// <param name="TenantId">The caller's tenant, when known (the retrieval context's tenant when there is one).</param>
/// <param name="SubjectId">The data subject the request concerns, when known.</param>
/// <param name="ModelId">The generation model id reported by the provider (or the requested one).</param>
/// <param name="GenerationOptions">Summary of the generation parameters (<see cref="GenerationOptionsSummary"/>).</param>
/// <param name="Strategy">The retrieval strategy that produced the context.</param>
/// <param name="StartedUtc">When the request started.</param>
/// <param name="LatencyMs">End-to-end wall-clock time of the request, verification included.</param>
/// <param name="QuerySha256">SHA-256 of <paramref name="Query"/>.</param>
/// <param name="ResponseSha256">SHA-256 of <paramref name="Response"/>.</param>
/// <param name="PromptSha256">
/// SHA-256 of the user-message prompt sent to the model (see
/// <see cref="RagResponse.PromptSha256"/>); system instructions are hashed in
/// <paramref name="GenerationOptions"/>.
/// </param>
/// <param name="RetrievedChunkSha256">SHA-256 of each context chunk's text, parallel to <paramref name="RetrievedChunkIds"/>.</param>
/// <param name="FaithfulnessMethod">
/// How <paramref name="FaithfulnessScore"/> was obtained: null when the caller
/// supplied it, otherwise e.g. <see cref="CitationGroundingPipeline.VerifierFaithfulnessMethod"/>
/// or <see cref="CitationGroundingPipeline.NotScoredFaithfulnessMethod"/> (score is 0 and means nothing).
/// </param>
/// <param name="RequestId">The request the answer belongs to (<see cref="Core.Authorization.RetrievalContext.RequestId"/>), when the request had a retrieval context.</param>
/// <param name="AclPolicyVersion">
/// The entitlements digest the answer was produced under
/// (<see cref="Core.Authorization.RetrievalContext.AclPolicyVersion"/>): a later replay can tell
/// whether the caller's grants changed since.
/// </param>
/// <param name="IndexGeneration">
/// The index generation the request was pinned to; without a retrieval context, the
/// generation stamped on the sources when they all agree, otherwise null.
/// </param>
/// <param name="RetrievedEvidence">
/// The <see cref="EvidenceIdentity"/> of each source in context (tenant, document, version,
/// chunk-text hash, locator, chunk id, generation), parallel to <paramref name="RetrievedChunkIds"/>.
/// Null on rows written before it existed.
/// </param>
public sealed record AuditEntry(
    DateTimeOffset TimestampUtc,
    string Query,
    IReadOnlyList<string> RetrievedChunkIds,
    string Response,
    IReadOnlyList<Citation> Citations,
    double FaithfulnessScore,
    string? UserId,
    string? QueryId = null,
    string? TenantId = null,
    string? SubjectId = null,
    string? ModelId = null,
    string? GenerationOptions = null,
    string? Strategy = null,
    DateTimeOffset? StartedUtc = null,
    long? LatencyMs = null,
    string? QuerySha256 = null,
    string? ResponseSha256 = null,
    string? PromptSha256 = null,
    IReadOnlyList<string>? RetrievedChunkSha256 = null,
    string? FaithfulnessMethod = null,
    string? RequestId = null,
    string? AclPolicyVersion = null,
    string? IndexGeneration = null,
    IReadOnlyList<EvidenceIdentity>? RetrievedEvidence = null);

/// <summary>
/// EU AI Act-aware audit logger. Captures the request shape — query,
/// sources in context, response, citations with their evidence pins,
/// faithfulness score, timestamp, optional user id, and content hashes — for
/// every grounded answer the system produces. The retention sink is injected
/// (file, Azure Monitor, Cosmos DB, etc.) so the same logger can run in dev
/// and in regulated production. To log every answer automatically, wrap the
/// pipeline with <see cref="CitationGroundingPipeline"/>.
/// Every write records its lag (row timestamp to end of write) on
/// <see cref="Observability.AuditMetrics.WriterLag"/> (<c>audit.writer.lag.seconds</c>).
/// </summary>
public sealed class AuditLogger
{
    private readonly Func<AuditEntry, Task> _sink;
    private readonly TimeProvider _time;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public AuditLogger(Func<AuditEntry, Task> sink)
        : this(sink, timeProvider: null)
    {
    }

    /// <param name="sink">Where each row is written.</param>
    /// <param name="timeProvider">The clock of the row timestamps and the lag measurement; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public AuditLogger(Func<AuditEntry, Task> sink, TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _sink = sink;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Build and write an entry from the raw request parts. The query, response
    /// and context-chunk hashes, and the evidence identity of each source, are computed here.
    /// </summary>
    public Task LogAsync(
        string query,
        IReadOnlyList<RetrievalResult> retrievedSources,
        string response,
        IReadOnlyList<Citation> citations,
        double faithfulnessScore,
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(retrievedSources);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(citations);

        var entry = new AuditEntry(
            TimestampUtc: _time.GetUtcNow(),
            Query: query,
            RetrievedChunkIds: [.. retrievedSources.Select(s => s.Chunk.ChunkId)],
            Response: response,
            Citations: citations,
            FaithfulnessScore: faithfulnessScore,
            UserId: userId,
            QuerySha256: CitationEvidence.Sha256(query),
            ResponseSha256: CitationEvidence.Sha256(response),
            RetrievedChunkSha256: [.. retrievedSources.Select(s => CitationEvidence.Sha256(s.Chunk.Text))],
            RetrievedEvidence: [.. retrievedSources.Select(s => s.ToEvidence())]);
        return LogAsync(entry, cancellationToken);
    }

    /// <summary>
    /// Write a fully built <paramref name="entry"/> to the sink, then record the writer lag:
    /// the seconds from <see cref="AuditEntry.TimestampUtc"/> to the end of the write.
    /// </summary>
    public async Task LogAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        cancellationToken.ThrowIfCancellationRequested();
        await _sink(entry).ConfigureAwait(false);
        var lag = (_time.GetUtcNow() - entry.TimestampUtc).TotalSeconds;
        Observability.AuditMetrics.WriterLag.Record(Math.Max(0, lag));
    }

    /// <summary>Convenience: append-only JSONL file sink.</summary>
    public static Func<AuditEntry, Task> JsonlFileSink(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var lockObj = new Lock();
        return entry =>
        {
            var line = JsonSerializer.Serialize(entry, JsonOptions);
            lock (lockObj)
            {
                File.AppendAllText(path, line + Environment.NewLine);
            }
            return Task.CompletedTask;
        };
    }
}
