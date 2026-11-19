using System.Collections.Immutable;
using System.Reflection;
using Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Indexing;
using SmartDocs.Retrieval;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Graph;
using SmartDocs.Retrieval.Hybrid;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Routing;

/// <summary>
/// The 3D wiring: <c>AddSmartDocsAuthorizedRetrieval()</c> composes the reader store as
/// <see cref="AuthorizedVectorStore"/> → (parent resolution) → <see cref="GenerationRoutingVectorStore"/>
/// → the pinned physical index, and every retriever that queries its own index (the
/// native hybrids, graph retrieval, the sparse leg) is wrapped by <see cref="AuthorizingRetriever"/>.
/// </summary>
public sealed class AuthorizedRetrievalWiringTests
{
    // ----- AddSmartDocsAuthorizedRetrieval ---------------------------------

    [Fact]
    public async Task The_reader_store_is_authorized_and_reads_the_pinned_physical_index()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        await world.PublishAsync("tenant-a", "doc-1", "tenant a published", Axis(0));
        await world.PrepareAsync("tenant-a", "doc-2", "tenant a prepared", Axis(0));
        await world.PublishAsync("tenant-b", "doc-1", "tenant b published", Axis(0));
        var services = WorldServices(world);
        services.AddSmartDocsInMemoryVectorStore("unguarded");
        services.AddSmartDocsAuthorizedRetrieval();
        await using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var store = Assert.IsType<AuthorizedVectorStore>(sp.GetRequiredService<IVectorStore>());
        Assert.Single(sp.GetServices<IVectorStore>());

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            Assert.Equal(PhysicalIndex, store.CollectionName);
            hits = await store.SearchAsync(Axis(0), 5);
        }

        Assert.Equal("tenant a published", Assert.Single(hits).Chunk.Text);
        Assert.Equal("smartdocs", store.CollectionName);
    }

    [Fact]
    public async Task Without_a_context_the_reader_store_refuses()
    {
        var world = new AuthorizationWorld();
        var services = WorldServices(world);
        services.AddSmartDocsAuthorizedRetrieval();
        await using var sp = services.BuildServiceProvider();

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(
            () => sp.GetRequiredService<IVectorStore>().SearchAsync(Axis(0), 3));

        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
    }

    [Fact]
    public async Task Without_a_disclosure_guard_the_reader_store_fails_closed_at_resolve()
    {
        var world = new AuthorizationWorld();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexGenerationRegistry>(new FixedGenerationRegistry());
        services.AddSingleton<IGenerationIndexProvisioner>(Provisioner(world));
        services.AddSmartDocsAuthorizedRetrieval();
        await using var sp = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IVectorStore>());
        Assert.Contains(nameof(IDisclosureGuard), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_ambient_accessor_is_registered_when_the_host_has_none()
    {
        var world = new AuthorizationWorld();
        var services = new ServiceCollection();
        services.AddSingleton<IIndexGenerationRegistry>(new FixedGenerationRegistry());
        services.AddSingleton<IGenerationIndexProvisioner>(Provisioner(world));
        services.AddSingleton<IDisclosureGuard>(world.Guard);
        services.AddSmartDocsAuthorizedRetrieval();
        await using var sp = services.BuildServiceProvider();

        Assert.IsType<AmbientRetrievalContextAccessor>(sp.GetRequiredService<IRetrievalContextAccessor>());
    }

    [Fact]
    public async Task Parent_resolution_sits_inside_the_guard_so_the_guard_checks_the_disclosed_parent()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        // The registry owns the parent row only; the store also holds two question
        // representations of it, which the registry has never heard of.
        var parent = await world.PublishAsync("tenant-a", "doc-1", "the parent passage", Axis(1));
        await world.Store.UpsertAsync([
            new EmbeddedChunk(IndexedRepresentation.For(parent, "question", 0), Axis(0), "test"),
            new EmbeddedChunk(IndexedRepresentation.For(parent, "question", 1), Axis(0), "test"),
        ]);
        var recording = new RecordingGuard(world.Guard);
        var services = WorldServices(world, recording);
        services.AddSmartDocsAuthorizedRetrieval(new AuthorizedRetrievalOptions
        {
            ParentResolution = inner => new ParentResolvingVectorStore(inner),
        });
        await using var sp = services.BuildServiceProvider();

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            hits = await sp.GetRequiredService<IVectorStore>().SearchAsync(Axis(0), 1);
        }

        var hit = Assert.Single(hits);
        Assert.Equal(parent.ChunkId, hit.Chunk.ChunkId);
        Assert.Equal("the parent passage", hit.Chunk.Text);
        Assert.All(recording.Seen, id => Assert.False(IndexedRepresentation.IsRepresentation(id), id));
    }

    // ----- AuthorizingRetriever around retrievers with their own index -----

    [Fact]
    public async Task AddSmartDocsAuthorizingRetriever_wraps_the_retriever_and_hands_it_the_accessor()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        IRetrievalContextAccessor? handed = null;
        var services = WorldServices(world);
        services.AddSmartDocsAuthorizingRetriever((_, accessor) =>
        {
            handed = accessor;
            return new FixedRetriever(Hit(theirs), Hit(mine));
        });
        await using var sp = services.BuildServiceProvider();

        var retriever = Assert.IsType<AuthorizingRetriever>(sp.GetRequiredService<IRetriever>());
        Assert.IsType<FixedRetriever>(retriever.Inner);
        Assert.Same(world.Accessor, handed);

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            hits = await retriever.RetrieveAsync("policy", 5);
        }
        Assert.Equal("mine", Assert.Single(hits).Chunk.Text);
    }

    [Fact]
    public async Task A_graph_retriever_registered_through_the_wrapper_is_tenant_scoped_and_guarded()
    {
        var world = new AuthorizationWorld();
        var services = WorldServices(world);
        services.AddSmartDocsAuthorizingRetriever((_, accessor) =>
            new GraphRetriever(new EntityExtractor(new StubChatClient(_ => "[]")), new InMemoryGraphStore(), contextAccessor: accessor));
        await using var sp = services.BuildServiceProvider();

        var retriever = Assert.IsType<AuthorizingRetriever>(sp.GetRequiredService<IRetriever>());
        var graph = Assert.IsType<GraphRetriever>(retriever.Inner);
        Assert.Same(world.Accessor, ContextAccessorOf(graph));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("who owns payroll?", 3));
    }

    [Theory]
    [InlineData("qdrant", typeof(QdrantHybridRetriever))]
    [InlineData("postgres", typeof(PostgresHybridRetriever))]
    [InlineData("azure", typeof(AzureAiSearchHybridRetriever))]
    public async Task Every_native_hybrid_retriever_is_wrapped_and_receives_the_context(string backend, Type expected)
    {
        var world = new AuthorizationWorld();
        var services = WorldServices(world);
        services.AddSingleton<IEmbeddingService>(new EmbeddingService(
            new StubEmbeddingGenerator(_ => [1f, 0f]), "stub-model", 1, NullLogger<EmbeddingService>.Instance));
        services.AddSmartDocsHybridRetriever(backend, new HybridRetrieverOptions
        {
            PostgresConnectionString = "Host=localhost;Database=smartdocs;Username=reader",
            QdrantCollectionName = "smartdocs",
            AzureEndpoint = new Uri("https://example.search.windows.net"),
            AzureIndexName = "smartdocs",
            AzureKeyCredential = new AzureKeyCredential("not-a-real-key"),
        });
        await using var sp = services.BuildServiceProvider();

        var retriever = Assert.IsType<AuthorizingRetriever>(sp.GetRequiredService<IRetriever>());
        Assert.IsType(expected, retriever.Inner);
        Assert.Same(world.Accessor, ContextAccessorOf(retriever.Inner));
        // No context: refused at the exit check before any network call.
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("parental leave", 3));
    }

    // ----- RetrieverModeFactory --------------------------------------------

    [Fact]
    public async Task The_guarded_factory_wraps_sparse_and_hybrid_but_leaves_the_store_backed_dense_leg_alone()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        var dense = new FixedRetriever(Hit(mine));
        var sparse = new FixedRetriever(Hit(theirs), Hit(mine));

        Assert.Same(dense, RetrieverModeFactory.Create("dense", dense, sparse, world.Accessor, world.Guard));
        var sparseOnly = Assert.IsType<AuthorizingRetriever>(RetrieverModeFactory.Create("sparse", dense, sparse, world.Accessor, world.Guard));
        var hybrid = Assert.IsType<AuthorizingRetriever>(RetrieverModeFactory.Create("hybrid", dense, sparse, world.Accessor, world.Guard));
        Assert.IsType<HybridRetriever>(hybrid.Inner);

        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            Assert.Equal("mine", Assert.Single(await sparseOnly.RetrieveAsync("policy", 5)).Chunk.Text);
            Assert.Equal("mine", Assert.Single(await hybrid.RetrieveAsync("policy", 5)).Chunk.Text);
        }
    }

    [Fact]
    public void The_guarded_factory_does_not_wrap_an_already_authorizing_retriever_twice()
    {
        var world = new AuthorizationWorld();
        var sparse = new AuthorizingRetriever(new FixedRetriever(), world.Accessor, world.Guard);

        Assert.Same(sparse, RetrieverModeFactory.Create("sparse", new FixedRetriever(), sparse, world.Accessor, world.Guard));
    }

    // ----- helpers ----------------------------------------------------------

    private static ServiceCollection WorldServices(AuthorizationWorld world, IDisclosureGuard? guard = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IIndexGenerationRegistry>(new FixedGenerationRegistry());
        services.AddSingleton<IGenerationIndexProvisioner>(Provisioner(world));
        services.AddSingleton<IRetrievalContextAccessor>(world.Accessor);
        services.AddSingleton(guard ?? world.Guard);
        return services;
    }

    private static InMemoryGenerationIndexProvisioner Provisioner(AuthorizationWorld world)
    {
        var provisioner = new InMemoryGenerationIndexProvisioner(name => throw new InvalidOperationException("readers never create " + name));
        provisioner.Attach(world.Store);
        return provisioner;
    }

    internal static object? ContextAccessorOf(object retriever) =>
        retriever.GetType().GetField("_contextAccessor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(retriever);

    /// <summary>A registry that knows the one published generation of <see cref="AuthorizationWorld"/>.</summary>
    private sealed class FixedGenerationRegistry : IIndexGenerationRegistry
    {
        private static readonly IndexGeneration Published = new(
            AuthorizationWorld.Generation,
            IndexGenerationState.Published,
            PhysicalIndex,
            new IndexGenerationSpec(new EmbeddingProfile("test", 4, "cosine"), "fixed", [new ParserIdentity("markdown-frontmatter", "2.0.0")], "in-memory/v1"),
            Revision: 3,
            CreatedUtc: DateTimeOffset.UnixEpoch,
            History: ImmutableArray<GenerationTransition>.Empty);

        public SmartDocs.Core.Registry.RegistryDurability Durability => SmartDocs.Core.Registry.RegistryDurability.Volatile;

        public Task<IndexGeneration?> GetAsync(string generationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(generationId == AuthorizationWorld.Generation ? Published : null);

        public IAsyncEnumerable<IndexGeneration> ListAsync(CancellationToken cancellationToken = default) =>
            new[] { Published }.ToAsyncEnumerable();

        public Task<IndexGeneration> CreateAsync(IndexGenerationSpec spec, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IndexGeneration> TransitionAsync(string generationId, IndexGenerationState to, long expectedRevision, string reason,
            GenerationValidationReport? validation = null, long? erasureWatermark = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Records the chunk ids every guard call saw.</summary>
    private sealed class RecordingGuard(IDisclosureGuard inner) : IDisclosureGuard
    {
        public List<string> Seen { get; } = [];

        public ValueTask<DisclosureResult> AuthorizeAsync(DisclosureBoundary boundary, RetrievalContext context,
            IReadOnlyList<RetrievalResult> candidates, CancellationToken cancellationToken = default)
        {
            Seen.AddRange(candidates.Select(c => c.Chunk.ChunkId));
            return inner.AuthorizeAsync(boundary, context, candidates, cancellationToken);
        }
    }
}

/// <summary>A retriever that returns a fixed list (its own index, as a hybrid or graph retriever would).</summary>
internal sealed class FixedRetriever(params RetrievalResult[] rows) : IRetriever
{
    public int Calls { get; private set; }

    public string Strategy => "fixed";

    public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. rows.Take(topK)]);
    }
}
