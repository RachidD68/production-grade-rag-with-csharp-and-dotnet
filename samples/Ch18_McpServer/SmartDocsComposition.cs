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
using SmartDocs.Retrieval.Graph;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.Retrieval;

namespace RagInDotNet.Samples.Ch18_McpServer;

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

    /// <summary>The one generation the offline corpus is published into.</summary>
    public const string GenerationId = "g-ch18-001";

    /// <summary>The physical index (the in-memory store) of <see cref="GenerationId"/>.</summary>
    public const string PhysicalIndexName = "smartdocs__g-ch18-001";

    private static readonly ParserIdentity Parser = new("ch18-corpus", "1.0.0");

    /// <summary>
    /// Publish the offline corpus into <paramref name="registry"/> and add the pipeline
    /// (embedder, pinned store, reranker, tenant-qualified chunk lookup, tenant-filtered
    /// graph retriever, ingest sink, ambient context accessor, active-generation pointer).
    /// </summary>
    public static IServiceCollection AddSmartDocsOfflinePipeline(this IServiceCollection services, IDocumentRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(registry);

        // Embedder + embedding service (query prefix is a pass-through offline).
        var generator = new BagOfWordsEmbeddingGenerator();
        var embeddingService = new EmbeddingService(
            generator, "bag-of-words-256", dimensions: 256, NullLogger<EmbeddingService>.Instance);

        // Publish both tenants' documents into the generation's physical index.
        var store = new InMemoryVectorStore(PhysicalIndexName);
        store.EnsureCollectionExistsAsync().GetAwaiter().GetResult();
        var publication = new DocumentPublicationService(embeddingService, store, registry, GenerationId);
        var lookup = new InMemoryChunkLookup();
        var demoRows = PublishAsync(publication, DemoTenant, Corpus.Build(), lookup).GetAwaiter().GetResult();
        PublishAsync(publication, OtherTenant, Corpus.BuildOtherTenant(), lookup).GetAwaiter().GetResult();

        var accessor = new AmbientRetrievalContextAccessor();
        services.AddSingleton<IRetrievalContextAccessor>(accessor);
        services.AddSingleton<IActiveGenerationPointer>(
            new InMemoryActiveGenerationPointer(new ActiveGeneration(GenerationId, PhysicalIndexName, "1")));

        services.AddSingleton<IEmbeddingService>(embeddingService);
        services.AddSingleton<IVectorStore>(store);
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
