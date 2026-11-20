using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Publication;
using SmartDocs.Mcp;
using SmartDocs.Reranking;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Graph;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace RagInDotNet.Samples.McpServer;

/// <summary>
/// Registers the offline SmartDocs pipeline the MCP tools depend on, shared by the stdio
/// and HTTP hosts so dev and prod stay in parity — only the transport, the
/// <see cref="IRetrievalScopeFactory"/>, the entitlement source and the registry backend
/// differ.
/// </summary>
/// <remarks>
/// <para>
/// The corpus is published, not just indexed: every document goes through
/// <see cref="DocumentPublicationService"/> (prepare → validate → publish) into one
/// generation, so each row carries its tenant, version and generation stamps and the
/// document registry owns it. That registry is the independent ownership index the
/// <see cref="DisclosureGuard"/> checks every disclosed row against.
/// </para>
/// <para>
/// Two tenants are published. <see cref="DemoTenant"/> owns the full corpus;
/// <see cref="OtherTenant"/> owns one document with the SAME id, <c>hr-vacation</c>, so the
/// hosts show that a chunk id is never ambiguous across tenants.
/// </para>
/// </remarks>
internal static class SmartDocsComposition
{
    /// <summary>The tenant that owns the full corpus (the stdio demo subject's tenant).</summary>
    public const string DemoTenant = "contoso-demo";

    /// <summary>A second tenant that owns its own <c>hr-vacation</c> document.</summary>
    public const string OtherTenant = "fabrikam";

    /// <summary>The alias (logical index) the generations' physical names derive from.</summary>
    public const string LogicalIndexName = "smartdocs";

    private static readonly ParserIdentity Parser = new("ch18-corpus", "1.0.0");

    private static readonly IndexGenerationSpec Spec = new(
        new EmbeddingProfile("bag-of-words-256", 256, "cosine"), "ch18-corpus", [Parser], "in-memory/v1",
        "offline MCP sample corpus");

    /// <summary>
    /// Publish the offline corpus into <paramref name="registry"/> and add the pipeline
    /// (embedder, authorized reader path over generation routing, reranker,
    /// tenant-qualified chunk lookup, tenant-filtered graph retriever, ingest sink, ambient
    /// context accessor, generation registry and active-generation pointer).
    /// </summary>
    /// <remarks>
    /// The corpus goes into one index generation (created, built, validated and published
    /// in an in-memory generation registry). The reader <see cref="IVectorStore"/> is the
    /// authorized reader path (<c>AddSmartDocsAuthorizedRetrieval</c>): an
    /// <c>AuthorizedVectorStore</c> over a <c>GenerationRoutingVectorStore</c>, so a tool call
    /// reads the physical index its request was pinned to, also after a cutover. The
    /// container must register an <see cref="IDisclosureGuard"/>
    /// (<see cref="AddSmartDocsDisclosureGuards"/>).
    /// </remarks>
    public static IServiceCollection AddSmartDocsOfflinePipeline(this IServiceCollection services, IDocumentRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(registry);

        // Embedder + embedding service (query prefix is a pass-through offline).
        var generator = new BagOfWordsEmbeddingGenerator();
        var embeddingService = new EmbeddingService(
            generator, "bag-of-words-256", dimensions: 256, NullLogger<EmbeddingService>.Instance);

        // One index generation: create it, provision its physical index, publish both
        // tenants' documents into it, then validate and publish the generation itself.
        var generations = new InMemoryIndexGenerationRegistry(LogicalIndexName);
        var provisioner = new InMemoryGenerationIndexProvisioner(name => new InMemoryVectorStore(name));
        var lookup = new InMemoryChunkLookup();
        var (generation, demoRows) = BuildGenerationAsync(generations, provisioner, embeddingService, registry, lookup)
            .GetAwaiter().GetResult();

        var accessor = new AmbientRetrievalContextAccessor();
        services.AddSingleton<IRetrievalContextAccessor>(accessor);
        services.AddSingleton<IIndexGenerationRegistry>(generations);
        services.AddSingleton<IGenerationIndexProvisioner>(provisioner);
        services.AddSingleton<IActiveGenerationPointer>(
            new InMemoryActiveGenerationPointer(new ActiveGeneration(generation.Id, generation.PhysicalIndexName, "1")));

        services.AddSingleton<IEmbeddingService>(embeddingService);
        // The reader path: AuthorizedVectorStore -> GenerationRoutingVectorStore -> the pinned index.
        services.AddSmartDocsAuthorizedRetrieval(new AuthorizedRetrievalOptions { LogicalName = LogicalIndexName });
        services.AddSingleton<IReranker, PassThroughReranker>();

        // Tenant-qualified by-id lookup over the published rows (get_chunk + ChunkResource).
        services.AddSingleton<ITenantChunkLookup>(lookup);
        services.AddSingleton<IChunkLookup>(lookup);

        // LazyGraphRAG over a graph built from the demo tenant's Public rows. The retriever
        // reads the same ambient context, so a traversal keeps only the caller's tenant.
        services.AddSingleton(_ =>
        {
            var chat = new OfflineChatClient();
            var extractor = new EntityExtractor(chat);
            var graph = new InMemoryGraphStore();
            new DocumentToGraphPipeline(extractor, graph)
                .IngestAsync(demoRows.Where(c => c.Metadata.ConfidentialityLevel == "Public"))
                .GetAwaiter().GetResult();
            return new LazyGraphRagRetriever(extractor, graph, chat, contextAccessor: accessor);
        });

        // Ingest write side (stub); the tenant comes from the context.
        services.AddSingleton<IIngestSink, InMemoryIngestSink>();

        return services;
    }

    /// <summary>
    /// Add the disclosure guards: the full <see cref="DisclosureGuard"/> (entitlements,
    /// metadata, <see cref="TenantGuard"/> ownership against <paramref name="registry"/>,
    /// published version) for the tools, and a <see cref="GraphSummaryGuard"/> for
    /// <c>graph_search</c>, whose summaries are not registry rows.
    /// </summary>
    public static IServiceCollection AddSmartDocsDisclosureGuards(
        this IServiceCollection services,
        IEntitlementSource entitlements,
        IDocumentRegistryReader registry)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(entitlements);
        ArgumentNullException.ThrowIfNull(registry);

        services.AddSingleton<ISecurityAlertSink, LoggingSecurityAlertSink>();
        services.AddSingleton(entitlements);
        services.AddSingleton<IDocumentRegistryReader>(registry);
        services.AddSingleton<IDisclosureGuard>(sp =>
        {
            var alerts = sp.GetRequiredService<ISecurityAlertSink>();
            return new DisclosureGuard(entitlements, registry, new TenantGuard(alerts), alerts,
                logger: sp.GetService<ILogger<DisclosureGuard>>());
        });
        services.AddSingleton(sp =>
        {
            var alerts = sp.GetRequiredService<ISecurityAlertSink>();
            return new GraphSummaryGuard(new DisclosureGuard(entitlements, registry: null, new TenantGuard(alerts), alerts,
                new DisclosureGuardOptions { RequireOwnershipIndex = false },
                logger: sp.GetService<ILogger<DisclosureGuard>>()));
        });
        return services;
    }

    // Discovered -> Preparing -> (publish the corpus) -> Validating -> Ready -> Published.
    private static async Task<(IndexGeneration Generation, List<DocumentChunk> DemoRows)> BuildGenerationAsync(
        InMemoryIndexGenerationRegistry generations,
        InMemoryGenerationIndexProvisioner provisioner,
        EmbeddingService embeddings,
        IDocumentRegistry registry,
        InMemoryChunkLookup lookup)
    {
        var generation = await generations.CreateAsync(Spec).ConfigureAwait(false);
        generation = await generations.TransitionAsync(generation.Id, IndexGenerationState.Preparing, generation.Revision, "build").ConfigureAwait(false);
        var store = await provisioner.CreateAsync(generation).ConfigureAwait(false);

        var publication = new DocumentPublicationService(embeddings, store, registry, generation.Id);
        var demoRows = await PublishAsync(publication, DemoTenant, Corpus.Build(), lookup).ConfigureAwait(false);
        await PublishAsync(publication, OtherTenant, Corpus.BuildOtherTenant(), lookup).ConfigureAwait(false);

        generation = await generations.TransitionAsync(generation.Id, IndexGenerationState.Validating, generation.Revision, "validate").ConfigureAwait(false);
        generation = await generations.TransitionAsync(generation.Id, IndexGenerationState.Ready, generation.Revision, "offline corpus").ConfigureAwait(false);
        generation = await generations.TransitionAsync(generation.Id, IndexGenerationState.Published, generation.Revision, "publish").ConfigureAwait(false);
        return (generation, demoRows);
    }

    // One revision per document: prepare (stamp, embed, upsert), validate, publish.
    private static async Task<List<DocumentChunk>> PublishAsync(
        DocumentPublicationService publication,
        string tenantId,
        IReadOnlyList<DocumentChunk> chunks,
        InMemoryChunkLookup lookup)
    {
        var published = new List<DocumentChunk>();
        foreach (var document in chunks.GroupBy(c => c.DocumentId, StringComparer.Ordinal))
        {
            var rows = document.ToList();
            var level = rows[0].Metadata.ConfidentialityLevel;
            var sha = ContentHash.Sha256Hex(string.Join("\n", rows.Select(r => r.Text)));
            var revision = new DocumentRevision(
                tenantId, document.Key, SourceSequence: 1,
                RevisionFingerprint.VersionOf(sha, Parser, tenantId, accessGroup: null, level),
                sha, $"corpus/{document.Key}.md", Parser, AccessGroup: null, level, DateTimeOffset.UnixEpoch);

            var prepared = await publication.PrepareAsync(revision, rows).ConfigureAwait(false);
            var report = await publication.ValidateAsync(prepared).ConfigureAwait(false);
            if (!report.IsValid)
            {
                throw new InvalidOperationException(
                    $"Corpus document '{tenantId}/{document.Key}' failed validation: {string.Join("; ", report.Problems)}");
            }
            await publication.PublishAsync(prepared).ConfigureAwait(false);
            foreach (var row in prepared.Rows)
            {
                lookup.Add(row.Chunk);
                published.Add(row.Chunk);
            }
        }
        return published;
    }
}

/// <summary>Writes every security incident (<c>tenant-leak-prevented</c>, ...) to the log, never chunk text.</summary>
internal sealed partial class LoggingSecurityAlertSink(ILogger<LoggingSecurityAlertSink> logger) : ISecurityAlertSink
{
    public Task RaiseAsync(SecurityIncident incident, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        Log.Incident(logger, incident.Kind, incident.Detail);
        return Task.CompletedTask;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Security incident {Kind}: {Detail}")]
        public static partial void Incident(ILogger logger, string kind, string detail);
    }
}
