using SmartDocs.Core.Documents;

namespace SmartDocs.UnitTests.Contracts;

public sealed class StorageKeyTests
{
    [Fact]
    public void Unstamped_point_key_is_the_chunk_id_so_existing_point_ids_are_kept()
    {
        var key = StorageKey.Unstamped("doc-1#0");

        Assert.False(key.IsStamped);
        Assert.Equal("doc-1#0", key.ToPointKey());
        Assert.Equal(new StorageKey(null, "doc-1#0", null), key);
    }

    [Fact]
    public void Same_chunk_id_in_two_tenants_gives_two_keys()
    {
        var a = new StorageKey("tenant-a", "doc-1#0", null);
        var b = new StorageKey("tenant-b", "doc-1#0", null);

        Assert.True(a.IsStamped);
        Assert.NotEqual(a, b);
        Assert.NotEqual(a.ToPointKey(), b.ToPointKey());
        Assert.NotEqual("doc-1#0", a.ToPointKey());
    }

    [Fact]
    public void Two_versions_of_one_chunk_give_two_keys()
    {
        var v1 = new StorageKey("tenant-a", "doc-1#0", "sha-1");
        var v2 = new StorageKey("tenant-a", "doc-1#0", "sha-2");

        Assert.NotEqual(v1.ToPointKey(), v2.ToPointKey());
        Assert.True(new StorageKey(null, "doc-1#0", "sha-1").IsStamped);
    }

    [Theory]
    [InlineData("a", "b/c", null, "a/b", "c", null)]
    [InlineData("t", "c@v", null, "t", "c", "v")]
    [InlineData(null, "a/b@c", null, "a", "b", "c")]
    [InlineData("t", "mem/user@x.com#0", "v", "t", "mem/user", "x.com#0@v")]
    public void Separator_characters_in_a_chunk_id_cannot_collide(
        string? t1, string c1, string? v1, string? t2, string c2, string? v2)
    {
        var first = new StorageKey(t1, c1, v1);
        var second = new StorageKey(t2, c2, v2);

        Assert.Equal(first.ToString(), second.ToString());   // the display form is ambiguous...
        Assert.NotEqual(first, second);                       // ...the key is not
        Assert.NotEqual(first.ToPointKey(), second.ToPointKey());
    }

    [Fact]
    public void Value_equality_over_the_three_components()
    {
        Assert.Equal(new StorageKey("t", "doc-1#0", "v"), new StorageKey("t", "doc-1#0", "v"));
        Assert.Equal(
            new StorageKey("t", "doc-1#0", "v").GetHashCode(),
            new StorageKey("t", "doc-1#0", "v").GetHashCode());
        Assert.NotEqual(new StorageKey("t", "doc-1#0", "v"), new StorageKey("t", "doc-1#0", null));
    }

    [Fact]
    public void ToString_is_for_display_and_omits_missing_parts()
    {
        Assert.Equal("tenant-a/doc-1#0@sha-1", new StorageKey("tenant-a", "doc-1#0", "sha-1").ToString());
        Assert.Equal("tenant-a/doc-1#0", new StorageKey("tenant-a", "doc-1#0", null).ToString());
        Assert.Equal("doc-1#0@sha-1", new StorageKey(null, "doc-1#0", "sha-1").ToString());
        Assert.Equal("doc-1#0", StorageKey.Unstamped("doc-1#0").ToString());
    }

    [Fact]
    public void Chunk_storage_key_follows_its_stamps_and_is_not_cached()
    {
        var chunk = ContractFixtures.Chunk(ContractFixtures.Meta(tenant: "tenant-a", version: "sha-1"));

        Assert.Equal(new StorageKey("tenant-a", "doc-1#0", "sha-1"), chunk.StorageKey);

        var moved = chunk with { Metadata = chunk.Metadata with { TenantId = "tenant-b", DocumentVersion = null } };
        Assert.Equal(new StorageKey("tenant-b", "doc-1#0", null), moved.StorageKey);

        var legacy = ContractFixtures.Chunk(ContractFixtures.Meta(tenant: null));
        Assert.Equal(StorageKey.Unstamped("doc-1#0"), legacy.StorageKey);
    }

    [Fact]
    public void Chunk_id_is_required()
    {
        Assert.Throws<ArgumentNullException>(() => new StorageKey("t", null!, null));
        Assert.Throws<ArgumentException>(() => StorageKey.Unstamped(""));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("	")]
    public void Empty_or_whitespace_tenant_or_version_is_rejected(string blank)
    {
        // ("", c, v) and (null, c, v) would digest to the same point key while comparing
        // unequal, so a blank stamp is refused instead of being silently aliased.
        Assert.Throws<ArgumentException>(() => new StorageKey(blank, "doc-1#0", "v"));
        Assert.Throws<ArgumentException>(() => new StorageKey("t", "doc-1#0", blank));

        var key = new StorageKey("t", "doc-1#0", "v");
        Assert.Throws<ArgumentException>(() => key with { TenantId = blank });
        Assert.Throws<ArgumentException>(() => key with { Version = blank });
    }

    [Fact]
    public void Null_tenant_and_version_stay_allowed()
    {
        var key = new StorageKey(null, "doc-1#0", null) with { TenantId = null, Version = null };
        Assert.False(key.IsStamped);
    }
}
