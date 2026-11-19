using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Security.Abstractions;

namespace SmartDocs.FailureLabs;

/// <summary>The pieces every lab shares: a hand-moved clock, offline embeddings, documents. Reference only.</summary>
internal static class LabParts
{
    public static readonly DateTimeOffset Start = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);
    public static readonly ParserIdentity Parser = new("markdown-frontmatter", "2.0.0");

    /// <summary>The offline embedding service: deterministic, no model, no key.</summary>
    public static EmbeddingService Embeddings() =>
        new(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId, HashingEmbeddingGenerator.Dimensions,
            NullLogger<EmbeddingService>.Instance, EmbeddingPrompt.None);

    public static Entitlements Grant(string clearance, params string[] groups) =>
        new(new SecurityContext(clearance), groups.ToImmutableHashSet(StringComparer.Ordinal));

    /// <summary>What the host's authentication handler would produce from a validated token.</summary>
    public static ClaimsPrincipal Principal(string tenant, string subject) =>
        new(new ClaimsIdentity([new Claim("tid", tenant), new Claim(ClaimTypes.NameIdentifier, subject)], authenticationType: "lab"));

    public static DocumentMetadata Metadata(string documentId, string tenant, string level = "Internal") =>
        new(documentId, "policies", "Operations", "Paris", level, "Policy", 2026, tenant, new DateOnly(2026, 11, 1), $"{tenant} {documentId}");

    /// <summary>One chunk per paragraph (paragraphs are separated by a blank line).</summary>
    public static List<DocumentChunk> Paragraphs(string documentId, string tenant, string text)
    {
        var metadata = Metadata(documentId, tenant);
        var chunks = new List<DocumentChunk>();
        var offset = 0;
        foreach (var paragraph in text.Split("\n\n"))
        {
            var start = text.IndexOf(paragraph, offset, StringComparison.Ordinal);
            chunks.Add(new DocumentChunk($"{documentId}#{chunks.Count}", documentId, chunks.Count, paragraph, start, start + paragraph.Length, metadata));
            offset = start + paragraph.Length;
        }
        return chunks;
    }

    public static DocumentRevision Revision(string tenant, string documentId, long sequence, string text, string level = "Internal")
    {
        var sha = ContentHash.Sha256Hex(text);
        return new DocumentRevision(
            tenant, documentId, sequence,
            RevisionFingerprint.VersionOf(sha, Parser, tenant, accessGroup: null, level),
            sha, $"{tenant}/{documentId}.md", Parser, AccessGroup: null, ConfidentialityLevel: level, ObservedUtc: Start);
    }

    /// <summary>Prepare, validate and publish one document; returns the stamped chunks.</summary>
    public static async Task<IReadOnlyList<DocumentChunk>> PublishAsync(
        DocumentPublicationService publisher, string tenant, string documentId, long sequence, string text, CancellationToken ct)
    {
        var prepared = await publisher.PrepareAsync(Revision(tenant, documentId, sequence, text), Paragraphs(documentId, tenant, text), ct)
            .ConfigureAwait(false);
        var report = await publisher.ValidateAsync(prepared, ct).ConfigureAwait(false);
        if (!report.IsValid)
        {
            throw new InvalidOperationException($"'{tenant}/{documentId}' failed validation: {string.Join("; ", report.Problems)}");
        }
        await publisher.PublishAsync(prepared, ct).ConfigureAwait(false);
        return [.. prepared.Rows.Select(r => r.Chunk)];
    }

    /// <summary>Every row of <paramref name="documentId"/> the store still holds, read directly (no authorization).</summary>
    public static async Task<int> RowsOfAsync(IVectorStore store, string documentId, CancellationToken ct)
    {
        var probe = new float[HashingEmbeddingGenerator.Dimensions];
        Array.Fill(probe, 1f);
        var rows = await store.SearchAsync(probe, 1000, MetadataFilter.Where(m => m.Id == documentId), ct).ConfigureAwait(false);
        return rows.Count;
    }

    public static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Flag(bool value) => value ? "True" : "False";
}

/// <summary>A clock the lab moves by hand, so a grace period or a TTL passes at once. Reference only.</summary>
internal sealed class LabClock(DateTimeOffset start) : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        lock (_lock)
        {
            _now += by;
        }
    }
}

/// <summary>Keeps the security incidents the guard raises. Reference only.</summary>
internal sealed class RecordingAlertSink : ISecurityAlertSink
{
    private readonly List<SecurityIncident> _incidents = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<SecurityIncident> Incidents
    {
        get
        {
            lock (_lock)
            {
                return [.. _incidents];
            }
        }
    }

    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        lock (_lock)
        {
            _incidents.Add(incident);
        }
        return Task.CompletedTask;
    }
}
