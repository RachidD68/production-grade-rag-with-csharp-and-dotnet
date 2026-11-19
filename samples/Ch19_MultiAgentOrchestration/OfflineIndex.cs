using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.VectorStores;

namespace RagInDotNet.Samples.Ch19_MultiAgentOrchestration;

/// <summary>
/// The offline retrieval stack: the two-tenant corpus, embedded with the bag-of-words
/// embedder into an in-memory store, read through <see cref="AuthorizedVectorStore"/>
/// (pre-filter on the ambient <see cref="RetrievalContext"/>, then the metadata guard at
/// the store exit). A search with no ambient context is denied.
/// </summary>
/// <param name="Retriever">The dense retriever over the authorized store.</param>
/// <param name="ChunkCount">How many chunks were indexed.</param>
/// <param name="DocumentCount">How many documents they came from.</param>
/// <param name="TenantCount">How many tenants own them.</param>
public sealed record OfflineIndex(IRetriever Retriever, int ChunkCount, int DocumentCount, int TenantCount)
{
    /// <summary>The physical index of the sample.</summary>
    public const string IndexName = "ch19-orchestration";

    /// <summary>Index the corpus and build the retriever.</summary>
    public static async Task<OfflineIndex> BuildAsync(CancellationToken cancellationToken = default)
    {
        var chunks = Corpus.Build();
        IEmbeddingGenerator<string, Embedding<float>> embedder = new BagOfWordsEmbeddingGenerator();
        var embeddingService = new EmbeddingService(
            embedder, "bag-of-words-256", 256, NullLogger<EmbeddingService>.Instance);

        var store = new InMemoryVectorStore(IndexName);
        await store.EnsureCollectionExistsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var chunk in chunks)
        {
            var embedded = await embeddingService.EmbedAsync(chunk, cancellationToken).ConfigureAwait(false);
            await store.UpsertAsync([embedded], cancellationToken).ConfigureAwait(false);
        }

        var authorized = new AuthorizedVectorStore(store, new AmbientRetrievalContextAccessor(), new MetadataDisclosureGuard());
        return new OfflineIndex(
            new DenseRetriever(embeddingService, authorized),
            chunks.Count,
            chunks.Select(c => c.DocumentId).Distinct(StringComparer.Ordinal).Count(),
            chunks.Select(c => c.Metadata.TenantId).Distinct(StringComparer.Ordinal).Count());
    }
}
