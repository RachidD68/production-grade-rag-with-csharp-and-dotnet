using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// F10 — a parsed <c>[Source N]</c> marker is a claim that still has to be
/// checked, not a verified citation. These tests pin the extraction contract:
/// nothing is labelled SUPPORTED by parsing alone, an out-of-range marker is
/// reported instead of silently dropped, and the claim text is the sentence the
/// marker actually annotates.
/// </summary>
public sealed class CitationStatusTests
{
    private static RetrievalResult Source(string docId, string text, string title = "T")
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", "Internal", "Policy",
            2026, "x", new DateOnly(2026, 1, 1), title);
        return new RetrievalResult(new DocumentChunk(docId + "#0", docId, 0, text, 10, 10 + text.Length, meta), 0.9);
    }

    [Fact]
    public void Parsed_markers_are_not_labelled_supported()
    {
        var citations = CitationPipeline.ExtractCitations(
            "Employees get 20 days [Source 1].", [Source("a", "20 days")]);

        var only = Assert.Single(citations);
        Assert.NotEqual("SUPPORTED", only.Confidence);
        Assert.Equal("UNVERIFIED", only.Confidence);
    }

    [Fact]
    public void Out_of_range_markers_are_reported_not_dropped()
    {
        var citations = CitationPipeline.ExtractCitations(
            "First [Source 1]. Second [Source 99]. Third [Source 0].", [Source("a", "x")]);

        Assert.Equal(3, citations.Count);
        Assert.Equal("UNVERIFIED", citations[0].Confidence);
        Assert.Equal("INVALID_MARKER", citations[1].Confidence);
        Assert.Equal(99, citations[1].SourceIndex);
        Assert.Equal(string.Empty, citations[1].ChunkId);
        Assert.Equal("INVALID_MARKER", citations[2].Confidence);
    }

    [Fact]
    public void Marker_after_the_full_stop_annotates_the_preceding_sentence()
    {
        // The repo's own answer style (samples/Ch24_TrustByDesign).
        var citations = CitationPipeline.ExtractCitations(
            "You are entitled to 25 vacation days per year. [Source 1]", [Source("a", "25 days")]);

        Assert.Equal("You are entitled to 25 vacation days per year.", Assert.Single(citations).ClaimText);
    }

    [Fact]
    public void Decimal_points_are_not_sentence_boundaries()
    {
        var citations = CitationPipeline.ExtractCitations(
            "The match rate is 2.5% of salary [Source 1]. Vesting is immediate.", [Source("a", "2.5%")]);

        Assert.Equal("The match rate is 2.5% of salary.", Assert.Single(citations).ClaimText);
    }

    [Fact]
    public void Citation_pins_the_retrieved_chunk_text_hash_and_offsets()
    {
        var source = Source("hr-001", "25 vacation days per year.");
        var signed = source with { Chunk = source.Chunk with { Provenance = "sig-abc" } };

        var c = Assert.Single(CitationPipeline.ExtractCitations("25 days [Source 1].", [signed]));

        Assert.Equal(CitationStatus.Unverified, c.Status);
        Assert.Equal("hr-001#0", c.ChunkId);
        Assert.Equal("hr-001", c.DocumentId);
        Assert.Equal(CitationEvidence.Sha256("25 vacation days per year."), c.ContentSha256);
        Assert.Equal(64, c.ContentSha256!.Length);
        Assert.Equal(10, c.StartCharOffset);
        Assert.Equal(10 + "25 vacation days per year.".Length, c.EndCharOffset);
        Assert.Null(c.DocumentVersion);
        Assert.Equal("sig-abc", c.ProvenanceSignature);
    }

    [Fact]
    public void Reingested_chunk_with_same_id_but_new_text_is_ChangedSinceAnswer()
    {
        // doc-1#1 is re-ingested with new text under the same positional id
        // (IngestEventConsumerTests' 'b' -> 'b2' scenario): the id still resolves,
        // but the evidence the answer saw is gone.
        var asRetrieved = Source("doc-1", "b");
        var c = Assert.Single(CitationPipeline.ExtractCitations("B holds [Source 1].", [asRetrieved]));
        var afterReingest = asRetrieved.Chunk with { Text = "b2" };

        Assert.Equal(CitationStatus.ChangedSinceAnswer, CitationEvidence.Check(c, afterReingest));
        Assert.Equal(CitationStatus.ChangedSinceAnswer, CitationEvidence.Check(c, current: null));
        Assert.Equal(CitationStatus.Unverified, CitationEvidence.Check(c, asRetrieved.Chunk));
    }

    [Fact]
    public void Unpinned_legacy_citation_cannot_be_proven_unchanged()
    {
        var legacy = new Citation("claim", 1, "doc-1#0", "doc-1", "T", "SUPPORTED");

        Assert.Equal(CitationStatus.Unverified, CitationEvidence.Check(legacy, Source("doc-1", "b").Chunk));
    }

    [Fact]
    public void Legacy_SUPPORTED_label_is_not_read_as_verified_support()
    {
        // The first-edition constructor and a first-edition JSON row carry the
        // same datum; both must land on Unverified, since no verifier ran.
        var viaConstructor = new Citation("claim", 1, "doc-1#0", "doc-1", "T", "SUPPORTED");
        var viaJson = System.Text.Json.JsonSerializer.Deserialize<Citation>(
            """{"ClaimText":"claim","SourceIndex":1,"ChunkId":"doc-1#0","DocumentId":"doc-1","Title":"T","Confidence":"SUPPORTED"}""")!;

        Assert.Equal(CitationStatus.Unverified, viaConstructor.Status);
        Assert.Equal(viaJson.Status, viaConstructor.Status);
        Assert.Equal(CitationStatus.Unsupported, new Citation("c", 1, "d#0", "d", "T", "UNSUPPORTED").Status);
    }

    [Fact]
    public async Task Only_the_verifier_can_mark_a_citation_supported()
    {
        var sources = new[] { Source("a", "20 days"), Source("b", "unlimited") };
        var parsed = CitationPipeline.ExtractCitations(
            "Employees get 20 days [Source 1]. Sick leave is capped [Source 2]. Odd [Source 7].", sources);
        var verifier = new ScriptedVerifier(claim => claim.StartsWith("Employees", StringComparison.Ordinal)
            ? CitationStatus.Supported
            : CitationStatus.Unsupported);

        var verified = await CitationPipeline.VerifyAsync(parsed, sources, verifier);

        Assert.All(parsed, c => Assert.NotEqual(CitationStatus.Supported, c.Status));
        Assert.Equal(CitationStatus.Supported, verified[0].Status);
        Assert.Equal(CitationStatus.Unsupported, verified[1].Status);
        Assert.Equal(CitationStatus.InvalidMarker, verified[2].Status);
        Assert.Equal(2, verifier.Calls); // the invalid marker is never sent to the judge
    }

    [Fact]
    public async Task Verifier_is_not_run_against_a_source_that_differs_from_the_pin()
    {
        var original = Source("a", "20 days");
        var parsed = CitationPipeline.ExtractCitations("20 days [Source 1].", [original]);
        var changed = new RetrievalResult(original.Chunk with { Text = "35 days" }, 0.9);
        var verifier = new ScriptedVerifier(_ => CitationStatus.Supported);

        var verified = await CitationPipeline.VerifyAsync(parsed, [changed], verifier);

        Assert.Equal(CitationStatus.Unverified, Assert.Single(verified).Status);
        Assert.Equal(0, verifier.Calls);
    }

    [Theory]
    [InlineData("SUPPORTED", CitationStatus.Supported)]
    [InlineData(" unsupported. ", CitationStatus.Unsupported)]
    [InlineData("Yes, I think so", CitationStatus.Unverified)]
    [InlineData("", CitationStatus.Unverified)]
    public async Task ChatClientCitationVerifier_reads_only_explicit_verdicts(string reply, CitationStatus expected)
    {
        string? seenPrompt = null;
        var judge = new StubChatClient(p => { seenPrompt = p; return reply; });
        var verifier = new ChatClientCitationVerifier(judge);

        var status = await verifier.VerifyAsync("Employees get 20 days.", Source("a", "20 paid days"));

        Assert.Equal(expected, status);
        Assert.Contains("20 paid days", seenPrompt, StringComparison.Ordinal);
        Assert.Contains("Employees get 20 days.", seenPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Citation_round_trips_through_json_with_a_readable_status()
    {
        var c = Assert.Single(CitationPipeline.ExtractCitations("x [Source 1].", [Source("a", "x")]));

        var json = System.Text.Json.JsonSerializer.Serialize(c);
        var back = System.Text.Json.JsonSerializer.Deserialize<Citation>(json);

        Assert.Contains("\"Status\":\"Unverified\"", json, StringComparison.Ordinal);
        Assert.Equal(c, back);
    }

    private sealed class ScriptedVerifier(Func<string, CitationStatus> verdict) : ICitationVerifier
    {
        public int Calls { get; private set; }

        public ValueTask<CitationStatus> VerifyAsync(string claimText, RetrievalResult source, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(verdict(claimText));
        }
    }
}
