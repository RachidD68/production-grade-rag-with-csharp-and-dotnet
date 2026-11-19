using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Publication;

namespace SmartDocs.Api.Composition;

/// <summary>
/// OfflineDemo's startup step: it builds the first index generation from
/// <see cref="DemoCorpus"/> through the real lifecycle (discover, prepare, publish every
/// document through <see cref="DocumentPublicationService"/>, validate, publish the
/// generation with a pointer compare-and-swap), so every row the demo serves carries its
/// tenant, version and generation stamps and the in-memory document registry owns it.
/// </summary>
/// <remarks>
/// It runs as a hosted service, before the server accepts a request, with the composed
/// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> (the offline hashing generator,
/// or a test double). The publication service it creates is composed with every
/// registered <see cref="IPublicationObserver"/>, so a later publish or unpublish through
/// <see cref="Publication"/> evicts the cached answers that cited the old version.
/// </remarks>
internal sealed class OfflineDemoSeeder(
    IEmbeddingGenerator<string, Embedding<float>> generator,
    IOptions<LlmClientOptions> llm,
    IIndexGenerationRegistry generations,
    IActiveGenerationPointer pointer,
    IGenerationIndexProvisioner provisioner,
    IDocumentRegistry documents,
    IEnumerable<IPublicationObserver> observers) : IHostedService
{
    /// <summary>The demo tenant every seeded row belongs to.</summary>
    public const string Tenant = "contoso-demo";

    /// <summary>The demo subject (<see cref="SmartDocs.Core.Authorization.DemoRetrievalScopeFactory"/>).</summary>
    public const string Subject = "demo-user";

    private static readonly ParserIdentity Parser = new("api-demo-corpus", "1.0.0");

    private DocumentPublicationService? _publication;

    /// <summary>The publication service of the demo generation; available once the host has started.</summary>
    public DocumentPublicationService Publication =>
        _publication ?? throw new InvalidOperationException("The OfflineDemo generation is not seeded yet; start the host first.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var model = llm.Value.EmbeddingModel;
        var probe = await generator.GenerateAsync(["dimension probe"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var embedder = new EmbeddingService(generator, model, probe[0].Vector.Length, NullLogger<EmbeddingService>.Instance);

        var lifecycle = new IndexGenerationLifecycle(
            generations, pointer, provisioner, new InMemoryErasureTombstoneLog(), documents);
        var spec = new IndexGenerationSpec(
            new EmbeddingProfile(model, probe[0].Vector.Length, "cosine"),
            ChunkerId: "demo-corpus/one-chunk-per-snippet",
            Parsers: [Parser],
            IndexFormatVersion: "in-memory/brute-force/v1",
            Reason: "OfflineDemo seed");

        var generation = await lifecycle.DiscoverAsync(spec, cancellationToken).ConfigureAwait(false);
        var (_, store) = await lifecycle.BeginPreparingAsync(generation.Id, cancellationToken).ConfigureAwait(false);
        var publication = new DocumentPublicationService(embedder, store, documents, generation.Id, observers: observers);

        foreach (var chunk in DemoCorpus.BuildChunks())
        {
            var sha = ContentHash.Sha256Hex(chunk.Text);
            var level = chunk.Metadata.ConfidentialityLevel;
            var revision = new DocumentRevision(
                Tenant, chunk.DocumentId, SourceSequence: 1,
                RevisionFingerprint.VersionOf(sha, Parser, Tenant, accessGroup: null, level),
                sha, $"demo-corpus/{chunk.DocumentId}.md", Parser, AccessGroup: null, level, DateTimeOffset.UnixEpoch);

            var prepared = await publication.PrepareAsync(revision, [chunk], cancellationToken).ConfigureAwait(false);
            var report = await publication.ValidateAsync(prepared, cancellationToken).ConfigureAwait(false);
            if (!report.IsValid)
            {
                throw new InvalidOperationException(
                    $"Demo document '{chunk.DocumentId}' failed validation: {string.Join("; ", report.Problems)}");
            }
            await publication.PublishAsync(prepared, cancellationToken).ConfigureAwait(false);
        }

        await lifecycle.ValidateAsync(generation.Id, cancellationToken).ConfigureAwait(false);
        await lifecycle.PublishAsync(generation.Id, expectedActive: null, cancellationToken).ConfigureAwait(false);
        _publication = publication;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
