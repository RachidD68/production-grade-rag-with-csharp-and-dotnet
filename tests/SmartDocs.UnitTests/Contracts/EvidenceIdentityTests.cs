using SmartDocs.Core.Documents;

namespace SmartDocs.UnitTests.Contracts;

public sealed class EvidenceIdentityTests
{
    [Fact]
    public void Hash_is_the_sha256_of_the_chunk_text()
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(), text: "abc");

        var evidence = EvidenceIdentity.From(chunk);

        // sha256("abc"), lower-case hex.
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", evidence.ContentSha256);
        Assert.Equal(ContentHash.Sha256Hex("abc"), evidence.ContentSha256);
    }

    [Fact]
    public void Identity_carries_the_stamps_and_the_storage_key_follows_the_component_rule()
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(tenant: "tenant-a", version: "sha-1", generation: "g-20261119-001"));

        var evidence = chunk.ToEvidence();

        Assert.Equal("tenant-a", evidence.TenantId);
        Assert.Equal("doc-1", evidence.DocumentId);
        Assert.Equal("sha-1", evidence.DocumentVersion);
        Assert.Equal("doc-1#0", evidence.ChunkId);
        Assert.Equal("g-20261119-001", evidence.IndexGeneration);
        Assert.Equal(new StorageKey("tenant-a", "doc-1#0", "sha-1"), evidence.StorageKey);
        Assert.Equal(chunk.StorageKey, evidence.StorageKey);
    }

    [Fact]
    public void A_with_copy_of_the_chunk_hashes_its_own_text()
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(), text: "original");

        var before = EvidenceIdentity.From(chunk);
        var after = EvidenceIdentity.From(chunk with { Text = "edited" });

        Assert.NotEqual(before.ContentSha256, after.ContentSha256);
        Assert.Equal(ContentHash.Sha256Hex("edited"), after.ContentSha256);
    }

    [Fact]
    public void Locator_falls_back_to_the_chunk_offsets()
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(), text: "0123456789");

        var evidence = new RetrievalResult(chunk, 0.9).ToEvidence();

        Assert.Equal(new EvidenceLocator(10, 20), evidence.Locator);
        Assert.Null(evidence.Locator.PageNumber);
    }

    [Fact]
    public void An_explicit_locator_wins()
    {
        var locator = new EvidenceLocator(10, 20, PageNumber: 3, Region: new RegionBox(0.1, 0.2, 0.5, 0.1), SectionPath: "Leave/Remote");
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta()) with { Locator = locator };

        Assert.Equal(locator, EvidenceIdentity.From(chunk).Locator);
    }
}
