using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.TestSupport;

/// <summary>
/// The storage-key cases every <see cref="IVectorStore"/> adapter must pass: rows are
/// identified by <see cref="StorageKey"/> (tenant, chunk id, version), not by chunk id.
/// </summary>
/// <remarks>
/// <para>
/// Each case is a protected method, and a derived test class declares one fact per
/// case. That keeps the fact attribute with the fixture: the in-memory fixture uses
/// <c>[Fact]</c>, and a live-service fixture (Qdrant, Azure AI Search) uses
/// <see cref="RequiresEnvFactAttribute"/>, so a run without the service reports the
/// cases as skipped instead of failing or passing them silently.
/// </para>
/// <para>
/// Every case asks <see cref="CreateStoreAsync"/> for a fresh, empty store and hands
/// it back to <see cref="DisposeStoreAsync"/> at the end.
/// </para>
/// </remarks>
public abstract class VectorStoreConformance
{
    /// <summary>The vector dimension of the rows the cases write.</summary>
    protected virtual int Dimensions => 4;

    /// <summary>A fresh, empty store whose collection exists.</summary>
    protected abstract Task<IVectorStore> CreateStoreAsync();

    /// <summary>Release a store created by <see cref="CreateStoreAsync"/> (drop the collection).</summary>
    protected virtual Task DisposeStoreAsync(IVectorStore store) => Task.CompletedTask;

    /// <summary>Upsert two versions of one chunk, then search: both rows survive.</summary>
    protected Task TwoVersionsOfOneChunkBothSurvive() => WithStoreAsync(async store =>
    {
        await store.UpsertAsync(
        [
            Row("tenant-a", "doc-1", 0, "sha-v1", Axis(0)),
            Row("tenant-a", "doc-1", 0, "sha-v2", Axis(0)),
        ]);

        var hits = await store.SearchAsync(Axis(0), topK: 10);

        Assert.Equal(2, hits.Count);
        Assert.Equal(["sha-v1", "sha-v2"], hits.Select(h => h.Chunk.Metadata.DocumentVersion!).Order(StringComparer.Ordinal));
        Assert.All(hits, h => Assert.Equal("doc-1#0", h.Chunk.ChunkId));
    });

    /// <summary>
    /// Two tenants, same document id <c>doc-1</c>: both rows survive, and a tenant
    /// pre-filter returns only that tenant's row.
    /// </summary>
    protected Task TwoTenantsWithTheSameDocumentIdBothSurvive() => WithStoreAsync(async store =>
    {
        await store.UpsertAsync(
        [
            Row("tenant-a", "doc-1", 0, "sha-v1", Axis(0), text: "tenant A's policy"),
            Row("tenant-b", "doc-1", 0, "sha-v1", Axis(0), text: "tenant B's policy"),
        ]);

        var all = await store.SearchAsync(Axis(0), topK: 10);
        Assert.Equal(["tenant-a", "tenant-b"], all.Select(h => h.Chunk.Metadata.TenantId!).Order(StringComparer.Ordinal));

        var onlyB = await store.SearchAsync(Axis(0), topK: 10, TenantFilter("tenant-b"));
        var hit = Assert.Single(onlyB);
        Assert.Equal("tenant-b", hit.Chunk.Metadata.TenantId);
        Assert.Equal("tenant B's policy", hit.Chunk.Text);
    });

    /// <summary><see cref="IVectorStore.DeleteByStorageKeyAsync"/> removes exactly one row.</summary>
    protected Task DeleteByStorageKeyRemovesExactlyOneRow() => WithStoreAsync(async store =>
    {
        var a1 = Row("tenant-a", "doc-1", 0, "sha-v1", Axis(0));
        var a2 = Row("tenant-a", "doc-1", 0, "sha-v2", Axis(0));
        var b1 = Row("tenant-b", "doc-1", 0, "sha-v1", Axis(0));
        await store.UpsertAsync([a1, a2, b1]);

        await store.DeleteByStorageKeyAsync([a1.Chunk.StorageKey]);

        var left = await store.SearchAsync(Axis(0), topK: 10);
        Assert.Equal(
            new[] { a2.Chunk.StorageKey, b1.Chunk.StorageKey }.Select(k => k.ToString()).Order(StringComparer.Ordinal),
            left.Select(h => h.Chunk.StorageKey.ToString()).Order(StringComparer.Ordinal));
    });

    /// <summary>
    /// <see cref="IVectorStore.DeleteAsync"/> by chunk id removes the unstamped row and
    /// leaves a stamped row with the same chunk id (the documented semantics).
    /// </summary>
    protected Task DeleteByChunkIdLeavesStampedRows() => WithStoreAsync(async store =>
    {
        var legacy = Row(null, "doc-1", 0, null, Axis(0), text: "legacy");
        var stamped = Row("tenant-a", "doc-1", 0, "sha-v1", Axis(0), text: "stamped");
        await store.UpsertAsync([legacy, stamped]);

        await store.DeleteAsync(["doc-1#0"]);

        var hit = Assert.Single(await store.SearchAsync(Axis(0), topK: 10));
        Assert.Equal("stamped", hit.Chunk.Text);
        Assert.Equal(stamped.Chunk.StorageKey, hit.Chunk.StorageKey);
    });

    /// <summary>A tenant pre-filter draws the top-k from that tenant only.</summary>
    protected Task TenantPrefilterDrawsTopKFromTheTenant() => WithStoreAsync(async store =>
    {
        // Tenant B's rows sit right on the query; tenant A's are further away.
        var rows = new List<EmbeddedChunk>();
        for (var i = 0; i < 5; i++)
        {
            rows.Add(Row("tenant-b", $"doc-b{i}", 0, "sha-v1", Axis(0)));
        }
        for (var i = 0; i < 3; i++)
        {
            rows.Add(Row("tenant-a", $"doc-a{i}", 0, "sha-v1", Blend(0, 1, 0.3f + (0.1f * i))));
        }
        await store.UpsertAsync(rows);

        var hits = await store.SearchAsync(Axis(0), topK: 2, TenantFilter("tenant-a"));

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Equal("tenant-a", h.Chunk.Metadata.TenantId));
    });

    /// <summary>The four row stamps and the chunk fields round-trip through the store.</summary>
    protected Task StampsRoundTrip() => WithStoreAsync(async store =>
    {
        var row = Row("tenant-a", "doc-1", 2, "sha-v1", Axis(1), text: "Remote work: two days a week.",
            accessGroup: "hr-managers", generation: "g-20261119-001");
        await store.UpsertAsync([row]);

        var hit = Assert.Single(await store.SearchAsync(Axis(1), topK: 1));
        var meta = hit.Chunk.Metadata;
        Assert.Equal("tenant-a", meta.TenantId);
        Assert.Equal("hr-managers", meta.AccessGroup);
        Assert.Equal("sha-v1", meta.DocumentVersion);
        Assert.Equal("g-20261119-001", meta.IndexGeneration);
        Assert.Equal(row.Chunk.ChunkId, hit.Chunk.ChunkId);
        Assert.Equal(row.Chunk.DocumentId, hit.Chunk.DocumentId);
        Assert.Equal(row.Chunk.ChunkIndex, hit.Chunk.ChunkIndex);
        Assert.Equal(row.Chunk.Text, hit.Chunk.Text);
        Assert.Equal(row.Chunk.StorageKey, hit.Chunk.StorageKey);
    });

    /// <summary>A row of the conformance corpus.</summary>
    protected static EmbeddedChunk Row(
        string? tenantId,
        string documentId,
        int chunkIndex,
        string? version,
        ReadOnlyMemory<float> vector,
        string text = "conformance row",
        string? accessGroup = null,
        string? generation = null)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "conformance", new DateOnly(2026, 1, 1), "Conformance " + documentId)
        {
            TenantId = tenantId,
            AccessGroup = accessGroup,
            DocumentVersion = version,
            IndexGeneration = generation,
        };
        var chunk = new DocumentChunk($"{documentId}#{chunkIndex}", documentId, chunkIndex, text, 0, text.Length, metadata);
        return new EmbeddedChunk(chunk, vector, "conformance");
    }

    /// <summary>The unit vector along <paramref name="axis"/>.</summary>
    protected ReadOnlyMemory<float> Axis(int axis)
    {
        var v = new float[Dimensions];
        v[axis] = 1f;
        return v;
    }

    /// <summary>A unit vector between two axes; <paramref name="towardSecond"/> in 0..1.</summary>
    protected ReadOnlyMemory<float> Blend(int first, int second, float towardSecond)
    {
        var v = new float[Dimensions];
        v[first] = 1f - towardSecond;
        v[second] = towardSecond;
        var norm = MathF.Sqrt((v[first] * v[first]) + (v[second] * v[second]));
        v[first] /= norm;
        v[second] /= norm;
        return v;
    }

    /// <summary><c>m.TenantId == tenantId</c>, the clause a RetrievalContext filter starts with.</summary>
    protected static MetadataFilter TenantFilter(string tenantId) =>
        MetadataFilter.Where(m => m.TenantId == tenantId);

    private async Task WithStoreAsync(Func<IVectorStore, Task> body)
    {
        var store = await CreateStoreAsync();
        try
        {
            await body(store);
        }
        finally
        {
            await DisposeStoreAsync(store);
        }
    }
}
