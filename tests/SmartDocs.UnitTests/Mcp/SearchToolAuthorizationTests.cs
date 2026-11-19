using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Mcp;
using SmartDocs.Reranking;
using SmartDocs.Reranking.DependencyInjection;
using SmartDocs.Retrieval;
using SmartDocs.UnitTests.Authorization;

namespace SmartDocs.UnitTests.Mcp;

/// <summary>
/// Authorization-order and rerank-count contract of <see cref="SearchTool"/>
/// (finding F08). The tool is resolved from a real <see cref="ServiceProvider"/>
/// exactly as the MCP SDK does it, over an in-memory vector store whose five
/// nearest chunks are <c>Internal</c> and whose next fifteen are <c>Public</c>.
/// A <c>Public</c> caller must get <c>k</c> Public hits back, and the reranker
/// (which may be a hosted service such as Cohere) must never receive a chunk the
/// caller is not cleared to see.
/// </summary>
public sealed class SearchToolAuthorizationTests
{
    private const int RestrictedCount = 5;
    private const int CorpusSize = 20;

    [Fact]
    public async Task SearchAndRerank_never_sends_a_chunk_outside_the_caller_scope_to_the_reranker()
    {
        var recorder = new RecordingReranker();
        var (sp, caller) = await BuildProviderAsync(recorder, "Public");
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        await tool.SearchAndRerankAsync("vacation policy", k: 5, candidateCount: 20);

        Assert.NotEmpty(recorder.Calls);
        Assert.All(recorder.Calls.SelectMany(c => c),
            hit => Assert.Equal("Public", hit.Chunk.Metadata.ConfidentialityLevel));
    }

    [Fact]
    public async Task SearchAndRerank_returns_k_authorized_hits_when_the_nearest_chunks_are_restricted()
    {
        var (sp, caller) = await BuildProviderAsync(new RecordingReranker(), "Public");
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        var results = await tool.SearchAndRerankAsync("vacation policy", k: 5, candidateCount: 20);

        Assert.Equal(5, results.Count);
        Assert.All(results, hit => Assert.Equal("Public", hit.Chunk.Metadata.ConfidentialityLevel));
    }

    [Fact]
    public async Task Search_returns_k_authorized_hits_when_the_nearest_chunks_are_restricted()
    {
        var (sp, caller) = await BuildProviderAsync(new RecordingReranker(), "Public");
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        var results = await tool.SearchAsync("vacation policy", k: 5);

        Assert.Equal(5, results.Count);
        Assert.All(results, hit => Assert.Equal("Public", hit.Chunk.Metadata.ConfidentialityLevel));
    }

    [Fact]
    public async Task SearchAndRerank_keeps_restricted_text_from_the_reranker_even_when_the_store_ignores_the_filter()
    {
        // A misbehaving adapter that drops the pre-filter on the floor. The tool's
        // defensive pool check must still keep restricted text from the reranker,
        // and its exit check must keep it out of the result.
        var recorder = new RecordingReranker();
        var (sp, caller) = await BuildProviderAsync(recorder, "Public", ignoreFilter: true);
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        var results = await tool.SearchAndRerankAsync("vacation policy", k: 5, candidateCount: 20);

        Assert.All(recorder.Calls.SelectMany(c => c),
            hit => Assert.Equal("Public", hit.Chunk.Metadata.ConfidentialityLevel));
        Assert.All(results, hit => Assert.Equal("Public", hit.Chunk.Metadata.ConfidentialityLevel));
    }

    [Fact]
    public async Task Search_never_reranks_even_when_the_host_registered_RerankingMiddleware()
    {
        var recorder = new RecordingReranker();
        var (sp, caller) = await BuildProviderAsync(recorder, "Confidential", decorateWithMiddleware: true);
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        await tool.SearchAsync("vacation policy", k: 5);

        Assert.Empty(recorder.Calls);
    }

    [Fact]
    public async Task SearchAndRerank_reranks_exactly_once_even_when_the_host_registered_RerankingMiddleware()
    {
        var recorder = new RecordingReranker();
        var (sp, caller) = await BuildProviderAsync(recorder, "Confidential", decorateWithMiddleware: true);
        await using var _ = sp;
        using var scope = AmbientRetrievalContextAccessor.Begin(caller);
        var tool = ActivatorUtilities.CreateInstance<SearchTool>(sp);

        var results = await tool.SearchAndRerankAsync("vacation policy", k: 5, candidateCount: 20);

        Assert.Single(recorder.Calls);
        Assert.Equal(5, results.Count);
    }

    // --- Composition ----------------------------------------------------------

    private static async Task<(ServiceProvider Provider, RetrievalContext Caller)> BuildProviderAsync(
        RecordingReranker reranker,
        string clearance,
        bool decorateWithMiddleware = false,
        bool ignoreFilter = false)
    {
        var embeddings = new AxisEmbeddingService();
        var world = new AuthorizationWorld();
        for (var i = 0; i < CorpusSize; i++)
        {
            var level = i < RestrictedCount ? "Internal" : "Public";
            // Cosine to the query axis decreases with i, so doc-00 is nearest.
            await world.PublishAsync("tenant-a", $"doc-{i:D2}", $"passage {i}", [1f, i * 0.1f, 0f, 0f], level);
        }
        IVectorStore store = ignoreFilter ? new FilterIgnoringStore(world.Store) : world.Store;

        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingService>(embeddings);
        services.AddSingleton(store);
        services.AddSingleton<IRetriever>(sp =>
            new DenseRetriever(sp.GetRequiredService<IEmbeddingService>(), sp.GetRequiredService<IVectorStore>()));
        if (decorateWithMiddleware)
        {
            services.AddOptions<SmartDocsOptions>();
            services.AddSmartDocsReranking();
        }
        // Registered last so it wins over the reranker AddSmartDocsReranking adds;
        // RerankingMiddleware resolves the same instance.
        services.AddSingleton<IReranker>(reranker);
        services.AddSingleton<IRetrievalContextAccessor>(world.Accessor);
        services.AddSingleton<IDisclosureGuard>(world.Guard);
        return (services.BuildServiceProvider(), world.Grant("tenant-a", "caller", clearance));
    }

    // --- Fakes -----------------------------------------------------------------

    /// <summary>Records every candidate list it is handed, then passes through.</summary>
    private sealed class RecordingReranker : IReranker
    {
        private readonly List<IReadOnlyList<RetrievalResult>> _calls = [];

        public IReadOnlyList<IReadOnlyList<RetrievalResult>> Calls => _calls;

        public string Implementation => "recording";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
        {
            _calls.Add([.. candidates]);
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
        }
    }

    /// <summary>Embeds every query onto the first axis; chunks are pre-embedded.</summary>
    private sealed class AxisEmbeddingService : IEmbeddingService
    {
        private static readonly float[] QueryAxis = [1f, 0f, 0f, 0f];

        public string EmbeddingModel => "axis-4";

        public int Dimensions => 4;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
            => Task.FromResult(new EmbeddedChunk(chunk, QueryAxis, EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult<ReadOnlyMemory<float>>(QueryAxis);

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

    /// <summary>A broken adapter: forwards every call but drops the metadata filter.</summary>
    private sealed class FilterIgnoringStore(IVectorStore inner) : IVectorStore
    {
        public string CollectionName => inner.CollectionName;

        public Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
            => inner.EnsureCollectionExistsAsync(cancellationToken);

        public Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
            => inner.UpsertAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
            ReadOnlyMemory<float> queryVector, int topK, MetadataFilter? filter = null, CancellationToken cancellationToken = default)
            => inner.SearchAsync(queryVector, topK, filter: null, cancellationToken);

        public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(chunkIds, cancellationToken);
    }
}
