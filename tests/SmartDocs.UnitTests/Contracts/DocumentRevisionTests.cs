using System.Text;
using SmartDocs.Core.Documents;
using SmartDocs.Generation.Citations;
using SmartDocs.Ingestion.Events;

namespace SmartDocs.UnitTests.Contracts;

public sealed class DocumentRevisionTests
{
    private static readonly ParserIdentity Markdown = new("markdown-frontmatter", "2.0.0");

    [Fact]
    public void ContentHash_string_and_bytes_agree()
    {
        Assert.Equal(ContentHash.Sha256Hex("héllo"), ContentHash.Sha256Hex(Encoding.UTF8.GetBytes("héllo")));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ContentHash.Sha256Hex(""));
    }

    [Fact]
    public void The_book_listed_hash_helpers_delegate_to_ContentHash()
    {
        Assert.Equal(ContentHash.Sha256Hex("chunk text"), ChunkContentHash.Compute("chunk text"));
        Assert.Equal(ContentHash.Sha256Hex("chunk text"), CitationEvidence.Sha256("chunk text"));
    }

    [Fact]
    public void Same_content_parser_and_acl_give_the_same_version()
    {
        var sha = ContentHash.Sha256Hex("body");

        var first = RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", "hr", "Internal");
        var second = RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", "hr", "Internal");

        Assert.Equal(first, second);
        Assert.StartsWith("sha-", first, StringComparison.Ordinal);
        Assert.Equal(4 + 16, first.Length);
    }

    [Fact]
    public void Each_component_moves_the_version()
    {
        var sha = ContentHash.Sha256Hex("body");
        var baseline = RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", "hr", "Internal");

        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(ContentHash.Sha256Hex("body2"), Markdown, "tenant-a", "hr", "Internal"));
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown with { Version = "2.0.1" }, "tenant-a", "hr", "Internal"));
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown with { Name = "pdfpig-text" }, "tenant-a", "hr", "Internal"));
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown, "tenant-b", "hr", "Internal"));
        // An ACL-only change is a new version, so publication observers fire.
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", "finance", "Internal"));
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", null, "Internal"));
        Assert.NotEqual(baseline, RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", "hr", "Restricted"));
    }

    [Fact]
    public void A_revision_carries_ordering_and_identity_separately()
    {
        var sha = ContentHash.Sha256Hex("body");
        var version = RevisionFingerprint.VersionOf(sha, Markdown, "tenant-a", null, "Internal");

        var revision = new DocumentRevision("tenant-a", "doc-1", SourceSequence: 7, version, sha,
            "data/hr/doc-1.md", Markdown, AccessGroup: null, "Internal", DateTimeOffset.UnixEpoch);

        Assert.Equal(7, revision.SourceSequence);
        Assert.Equal(version, revision.Version);
    }
}
