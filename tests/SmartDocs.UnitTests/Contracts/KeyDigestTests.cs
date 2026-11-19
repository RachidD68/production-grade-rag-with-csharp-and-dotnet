using SmartDocs.Core.Hashing;

namespace SmartDocs.UnitTests.Contracts;

public sealed class KeyDigestTests
{
    [Fact]
    public void Digest_is_the_length_prefixed_sha256_the_caches_already_use()
    {
        // sha256("8:tenant-a|7:doc-1#0|2:v1|"): the encoding CacheKeys.Digest has always used.
        Assert.Equal(
            "f261c89472f9504fb7780df8e0ffa21f3d664f6919e0cdc242008db7f68ea637",
            KeyDigest.Of("tenant-a", "doc-1#0", "v1"));
    }

    [Fact]
    public void Length_prefixes_keep_different_tuples_apart()
    {
        Assert.NotEqual(KeyDigest.Of("ab"), KeyDigest.Of("a", "b"));
        Assert.NotEqual(KeyDigest.Of("a/b", "c"), KeyDigest.Of("a", "b/c"));
        Assert.NotEqual(KeyDigest.Of("a|1:b"), KeyDigest.Of("a", "b"));
    }

    [Fact]
    public void Null_part_is_rejected() =>
        Assert.Throws<ArgumentNullException>(() => KeyDigest.Of("a", null!));
}
