using System.Collections.Immutable;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Hybrid;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// <see cref="QdrantHybridRetriever"/> with an <see cref="IRetrievalContextAccessor"/>:
/// the caller's base filter enters both prefetch legs and the fused query, and the
/// query runs against the physical index the request is pinned to.
/// </summary>
public sealed class QdrantHybridRetrieverContextTests
{
    [Fact]
    public async Task Without_an_accessor_the_query_is_unchanged()
    {
        var fake = QueryServer();
        var retriever = new QdrantHybridRetriever(fake.Client, new FixedEmbeddings(), "smartdocs-hybrid");

        await retriever.RetrieveAsync("remote work", topK: 3);

        var query = fake.Requests<QueryPoints>("Points/Query").Single();
        Assert.Equal("smartdocs-hybrid", query.CollectionName);
        Assert.Null(query.Filter);
        Assert.All(query.Prefetch, p => Assert.Null(p.Filter));
    }

    [Fact]
    public async Task With_a_context_the_pinned_index_and_base_filter_enter_the_native_query()
    {
        var fake = QueryServer();
        var accessor = new FixedAccessor(Context());
        var retriever = new QdrantHybridRetriever(fake.Client, new FixedEmbeddings(), "smartdocs-hybrid",
            contextAccessor: accessor);

        await retriever.RetrieveAsync("remote work", topK: 3);

        var query = fake.Requests<QueryPoints>("Points/Query").Single();
        Assert.Equal("smartdocs__g-20261119-001", query.CollectionName);
        Assert.Contains(query.Filter.Must, c => c.Field?.Key == "tenant_id" && c.Field.Match.Keyword == "tenant-a");
        Assert.Equal(2, query.Prefetch.Count);
        Assert.All(query.Prefetch, p => Assert.Equal(query.Filter, p.Filter));
    }

    [Fact]
    public async Task An_accessor_without_a_current_context_fails_closed()
    {
        var fake = QueryServer();
        var retriever = new QdrantHybridRetriever(fake.Client, new FixedEmbeddings(), "smartdocs-hybrid",
            contextAccessor: new FixedAccessor(null));

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("remote work", topK: 3));

        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Hits_carry_the_row_stamps()
    {
        var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work")
        {
            TenantId = "tenant-a",
            AccessGroup = "hr-managers",
            DocumentVersion = "sha-v1",
            IndexGeneration = "g-20261119-001",
        };
        var point = QdrantVectorStore.BuildPoint(new EmbeddedChunk(
            new DocumentChunk("doc-1#0", "doc-1", 0, "Remote work: two days a week.", 0, 29, metadata),
            new float[] { 1, 0 }, "test-model"));
        var fake = new QdrantFakeGrpc().On("Points/Query", _ =>
        {
            var scored = new ScoredPoint { Id = point.Id, Score = 0.5f };
            scored.Payload.Add(point.Payload);
            var response = new QueryResponse();
            response.Result.Add(scored);
            return response;
        });
        var retriever = new QdrantHybridRetriever(fake.Client, new FixedEmbeddings(), "smartdocs-hybrid");

        var hit = Assert.Single(await retriever.RetrieveAsync("remote work", topK: 1));

        Assert.Equal(metadata, hit.Chunk.Metadata);
        Assert.Equal(new StorageKey("tenant-a", "doc-1#0", "sha-v1"), hit.Chunk.StorageKey);
    }

    private static QdrantFakeGrpc QueryServer() =>
        new QdrantFakeGrpc().On("Points/Query", _ => new QueryResponse());

    private static RetrievalContext Context() => new()
    {
        TenantId = "tenant-a",
        SubjectId = "user-1",
        Security = new SecurityContext("Internal"),
        Groups = ImmutableHashSet.Create(StringComparer.Ordinal, "hr-managers"),
        AclPolicyVersion = "acl:test",
        IndexGeneration = "g-20261119-001",
        PhysicalIndexName = "smartdocs__g-20261119-001",
        RequestId = "req-1",
    };

    private sealed class FixedAccessor(RetrievalContext? context) : IRetrievalContextAccessor
    {
        public RetrievalContext? Current => context;
    }

    private sealed class FixedEmbeddings : IEmbeddingService
    {
        public string EmbeddingModel => "test-model";

        public int Dimensions => 2;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddedChunk(chunk, new float[] { 1, 0 }, EmbeddingModel));

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return await EmbedAsync(chunk, cancellationToken);
            }
        }

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(new float[] { 1, 0 });
    }
}
