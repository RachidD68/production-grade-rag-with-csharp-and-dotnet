using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;

namespace SmartDocs.UnitTests.Generation;

/// <summary>
/// <see cref="CitationEvidence.Check"/> compares the whole pin, not just the text hash:
/// a new document version under the same text (an ACL-only change is a new version)
/// and a row of another tenant under the same chunk id are both evidence the answer
/// did not see. The generation is an audit stamp only: re-embedding the same version
/// into a new generation is the same evidence.
/// </summary>
public sealed class CitationEvidenceCheckTests
{
    private static DocumentChunk Stamped(string text, string tenant = "tenant-a", string version = "sha-1111111111111111", string generation = "g-1") =>
        new("doc-1#0", "doc-1", 0, text, 0, text.Length,
            new DocumentMetadata("doc-1", "hr", "HR", "x", "Internal", "Policy", 2026, "x", new DateOnly(2026, 1, 1), "T")
            {
                TenantId = tenant,
                DocumentVersion = version,
                IndexGeneration = generation,
            });

    private static Citation Pin(DocumentChunk asAnswered) =>
        Assert.Single(CitationPipeline.ExtractCitations("x [Source 1].", [new RetrievalResult(asAnswered, 0.9)]));

    [Fact]
    public void Same_text_under_a_new_document_version_is_ChangedSinceAnswer()
    {
        var c = Pin(Stamped("b"));

        Assert.Equal(CitationStatus.ChangedSinceAnswer, CitationEvidence.Check(c, Stamped("b", version: "sha-2222222222222222")));
        Assert.Equal(CitationStatus.ChangedSinceAnswer, CitationEvidence.Check(c, Stamped("b") with { Metadata = Stamped("b").Metadata with { DocumentVersion = null } }));
    }

    [Fact]
    public void Another_tenants_row_under_the_same_chunk_id_is_ChangedSinceAnswer()
    {
        var c = Pin(Stamped("b"));

        Assert.Equal(CitationStatus.ChangedSinceAnswer, CitationEvidence.Check(c, Stamped("b", tenant: "tenant-b")));
    }

    [Fact]
    public void A_new_generation_of_the_same_version_is_the_same_evidence()
    {
        var c = Pin(Stamped("b"));

        Assert.Equal(CitationStatus.Unverified, CitationEvidence.Check(c, Stamped("b", generation: "g-2")));
    }

    [Fact]
    public void An_unstamped_pin_compares_the_hash_only()
    {
        var unstamped = Pin(Stamped("b")) with { TenantId = null, DocumentVersion = null, IndexGeneration = null };

        Assert.Equal(CitationStatus.Unverified, CitationEvidence.Check(unstamped, Stamped("b", tenant: "x", version: "sha-9")));
    }
}
