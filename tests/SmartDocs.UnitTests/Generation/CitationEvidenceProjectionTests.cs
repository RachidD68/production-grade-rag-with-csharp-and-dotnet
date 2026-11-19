using System.Text.Json;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// §2.6 — <see cref="Citation.Evidence"/> is a projection over the pin the
/// citation already stores (hash, offsets, document version) plus the two new
/// stamps (<see cref="Citation.TenantId"/>, <see cref="Citation.IndexGeneration"/>).
/// There is one stored copy of each field, so the projection cannot disagree with them.
/// </summary>
public sealed class CitationEvidenceProjectionTests
{
    private static RetrievalResult Stamped(string tenant, string docId, string text, string version = "sha-0011223344556677", string generation = "g-7")
    {
        var meta = new DocumentMetadata(docId, "hr", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title " + docId)
        {
            TenantId = tenant,
            DocumentVersion = version,
            IndexGeneration = generation,
        };
        return new RetrievalResult(new DocumentChunk(docId + "#0", docId, 0, text, 12, 12 + text.Length, meta), 0.9);
    }

    [Fact]
    public void Extracted_citation_carries_the_tenant_version_and_generation_stamps()
    {
        var source = Stamped("contoso", "hr-001", "25 vacation days per year.");

        var c = Assert.Single(CitationPipeline.ExtractCitations("25 days [Source 1].", [source]));

        Assert.Equal("contoso", c.TenantId);
        Assert.Equal("sha-0011223344556677", c.DocumentVersion);
        Assert.Equal("g-7", c.IndexGeneration);
    }

    [Fact]
    public void Evidence_projection_equals_the_evidence_identity_of_the_cited_chunk()
    {
        var source = Stamped("contoso", "hr-001", "25 vacation days per year.");

        var c = Assert.Single(CitationPipeline.ExtractCitations("25 days [Source 1].", [source]));

        Assert.NotNull(c.Evidence);
        Assert.Equal(source.ToEvidence(), c.Evidence);
        Assert.Equal(source.Chunk.StorageKey, c.Evidence.StorageKey);
    }

    [Fact]
    public void A_located_chunk_is_matched_by_storage_key_and_hash_not_by_record_equality()
    {
        // The pin keeps the offsets only; the chunk's own locator also carries the page,
        // region and section. Replay and audit code must compare with Pins, never ==.
        var plain = Stamped("contoso", "hr-001", "25 vacation days per year.");
        var located = plain with
        {
            Chunk = plain.Chunk with { Locator = new EvidenceLocator(12, 38, PageNumber: 4, SectionPath: "Leave/Annual") },
        };
        var c = Assert.Single(CitationPipeline.ExtractCitations("25 days [Source 1].", [located]));

        Assert.NotEqual(located.ToEvidence(), c.Evidence);
        Assert.True(CitationEvidence.Pins(c, located.ToEvidence()));
        Assert.False(CitationEvidence.Pins(c, Stamped("fabrikam", "hr-001", "25 vacation days per year.").ToEvidence()));
        Assert.False(CitationEvidence.Pins(c, Stamped("contoso", "hr-001", "30 vacation days per year.").ToEvidence()));
        Assert.False(CitationEvidence.Pins(c, Stamped("contoso", "hr-001", "25 vacation days per year.", version: "sha-ffffffffffffffff").ToEvidence()));
        Assert.False(CitationEvidence.Pins(new Citation("claim", 1, "hr-001#0", "hr-001", "T", "SUPPORTED"), located.ToEvidence()));
    }

    [Fact]
    public void Evidence_is_null_for_an_unpinned_citation_and_for_an_invalid_marker()
    {
        var legacy = new Citation("claim", 1, "doc-1#0", "doc-1", "T", "SUPPORTED");
        var invalid = Assert.Single(CitationPipeline.ExtractCitations("Odd [Source 4].", [Stamped("t", "a", "x")]));

        Assert.Null(legacy.Evidence);
        Assert.Null(invalid.Evidence);
    }

    [Fact]
    public void Evidence_follows_the_stored_fields_because_it_is_never_cached()
    {
        var c = Assert.Single(CitationPipeline.ExtractCitations("x [Source 1].", [Stamped("contoso", "a", "x")]));

        var moved = c with { TenantId = "fabrikam", DocumentVersion = "sha-ffffffffffffffff", IndexGeneration = "g-8" };

        Assert.Equal(new StorageKey("fabrikam", "a#0", "sha-ffffffffffffffff"), moved.Evidence!.StorageKey);
        Assert.Equal("g-8", moved.Evidence.IndexGeneration);
        Assert.Equal(new StorageKey("contoso", "a#0", "sha-0011223344556677"), c.Evidence!.StorageKey);
    }

    [Fact]
    public void Evidence_locator_is_built_from_the_pinned_offsets()
    {
        var source = Stamped("contoso", "a", "alpha");

        var evidence = Assert.Single(CitationPipeline.ExtractCitations("x [Source 1].", [source])).Evidence!;

        Assert.Equal(new EvidenceLocator(12, 17), evidence.Locator);
    }

    [Fact]
    public void Stamps_round_trip_through_json_and_the_projection_is_not_stored()
    {
        var c = Assert.Single(CitationPipeline.ExtractCitations("x [Source 1].", [Stamped("contoso", "a", "x")]));

        var json = JsonSerializer.Serialize(c);
        var back = JsonSerializer.Deserialize<Citation>(json)!;

        Assert.DoesNotContain("\"Evidence\"", json, StringComparison.Ordinal);
        Assert.Contains("\"TenantId\":\"contoso\"", json, StringComparison.Ordinal);
        Assert.Contains("\"IndexGeneration\":\"g-7\"", json, StringComparison.Ordinal);
        Assert.Equal(c, back);
        Assert.Equal(c.Evidence, back.Evidence);
    }
}
