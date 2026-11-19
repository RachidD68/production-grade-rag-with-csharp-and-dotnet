using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Hybrid;
using SmartDocs.UnitTests.Contracts;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// <see cref="AzureAiSearchHybridRetriever"/> with an <see cref="IRetrievalContextAccessor"/>:
/// the request's base filter enters the native query as an OData pre-filter, and the
/// query goes to the physical index the request is pinned to, never to the alias.
/// The fake search client captures the request instead of answering it.
/// </summary>
public sealed class AzureAiSearchHybridContextTests
{
    private const string Alias = "smartdocs";

    [Fact]
    public async Task With_a_context_the_query_targets_the_pinned_index_with_the_context_filter()
    {
        var service = new FakeSearchIndexClient();
        var retriever = new AzureAiSearchHybridRetriever(service, Alias, new FixedEmbeddings(),
            contextAccessor: new AmbientRetrievalContextAccessor());
        var ctx = AuthorizationFixtures.Context(tenant: "tenant-a", groups: ["hr"], physicalIndex: "smartdocs__g-20261119-002");

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            await Assert.ThrowsAsync<FakeSearchClient.SearchCapturedException>(() => retriever.RetrieveAsync("remote work", 5));
        }

        Assert.False(service.SearchClients.ContainsKey(Alias));
        var captured = Assert.Single(service.SearchClients["smartdocs__g-20261119-002"].Searches);
        Assert.Equal("remote work", captured.SearchText);
        Assert.Equal(5, captured.Options.Size);
        Assert.Contains("tenant_id eq 'tenant-a'", captured.Options.Filter, StringComparison.Ordinal);
        Assert.Contains("(access_group eq null or search.in(access_group, 'hr', '|'))", captured.Options.Filter, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_an_accessor_but_no_context_the_retriever_refuses_before_searching()
    {
        var service = new FakeSearchIndexClient();
        var retriever = new AzureAiSearchHybridRetriever(service, Alias, new FixedEmbeddings(),
            contextAccessor: new AmbientRetrievalContextAccessor());

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("remote work", 5));

        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
        Assert.Empty(service.SearchClients.Values.SelectMany(c => c.Searches));
    }

    [Fact]
    public async Task Without_an_accessor_the_query_is_unfiltered_on_the_configured_index()
    {
        var service = new FakeSearchIndexClient();
        var retriever = new AzureAiSearchHybridRetriever(service, "chunks", new FixedEmbeddings());

        await Assert.ThrowsAsync<FakeSearchClient.SearchCapturedException>(() => retriever.RetrieveAsync("remote work", 3));

        var captured = Assert.Single(service.SearchClients["chunks"].Searches);
        Assert.Null(captured.Options.Filter);
    }

    private sealed class FixedEmbeddings : IEmbeddingService
    {
        private static readonly float[] Vector = [1f, 0f, 0f];

        public string EmbeddingModel => "fixed";

        public int Dimensions => 3;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddedChunk(chunk, Vector, EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(Vector);

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return await EmbedAsync(chunk, cancellationToken);
            }
        }
    }
}
