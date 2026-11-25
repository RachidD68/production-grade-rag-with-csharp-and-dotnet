using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;

namespace SmartDocs.UnitTests.Performance;

/// <summary>DI helpers compose scoped, partitioned caches over the existing registrations.</summary>
public sealed class CachingRegistrationTests
{
    [Fact]
    public async Task AddRetrievalCache_partitions_by_the_ambient_retrieval_context_and_keeps_a_singleton_inner()
    {
        var inner = new CountingRetriever();
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(_ => inner);
        services.AddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.AddRetrievalCache();

        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await AskAsync(provider, CacheScopeIsolationTests.Ctx("Confidential"));
        await AskAsync(provider, CacheScopeIsolationTests.Ctx("Confidential"));                    // same partition: hit
        await AskAsync(provider, CacheScopeIsolationTests.Ctx("Internal"));                        // other clearance: miss
        await AskAsync(provider, CacheScopeIsolationTests.Ctx("Confidential", tenant: "tenant-b")); // other tenant: miss

        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task AddSmartDocsCacheScope_registers_the_retrieval_context_scope_when_an_accessor_exists()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.AddSmartDocsCacheScope();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var cacheScope = scope.ServiceProvider.GetRequiredService<ICacheScope>();

        Assert.IsType<RetrievalContextCacheScope>(cacheScope);
        Assert.Null(cacheScope.PartitionKey);   // outside a retrieval scope: bypass
        var ctx = CacheScopeIsolationTests.Ctx("Internal");
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            Assert.Equal(ctx.PartitionKey, cacheScope.PartitionKey);
            Assert.Same(ctx, cacheScope.Context);
        }
    }

    [Fact]
    public async Task A_scoped_security_context_alone_no_longer_partitions_the_cache()
    {
        // The transitional SecurityContext partition (clearance, office, silo) had no tenant
        // and no policy version. The API now begins a RetrievalContext per request, so a host
        // with only a SecurityContext bypasses the cache instead of sharing it across tenants.
        var inner = new CountingRetriever();
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(_ => inner);
        services.AddScoped(_ => CurrentSecurity.Value!);
        services.AddRetrievalCache();

        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await AskAsync(provider, new SecurityContext("Confidential"));
        await AskAsync(provider, new SecurityContext("Confidential")); // no partition: bypass
        await AskAsync(provider, new SecurityContext("Internal"));

        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task Without_an_accessor_or_a_security_context_every_lookup_bypasses()
    {
        var inner = new CountingRetriever();
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(inner);
        services.AddRetrievalCache();

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        for (int i = 0; i < 2; i++)
        {
            await using var scope = provider.CreateAsyncScope();
            var retriever = scope.ServiceProvider.GetRequiredService<IRetriever>();
            Assert.IsType<RetrievalCache>(retriever);
            await retriever.RetrieveAsync("q", 3);
        }

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_registered_disclosure_guard_reauthorizes_every_retrieval_cache_hit()
    {
        var guard = new CountingGuard();
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(new CountingRetriever());
        services.AddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.AddSingleton<IDisclosureGuard>(guard);
        services.AddRetrievalCache();
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var ctx = CacheScopeIsolationTests.Ctx("Internal");
        await AskAsync(provider, ctx);   // miss: the write is checked
        await AskAsync(provider, ctx);   // hit: reauthorized

        Assert.Equal([DisclosureBoundary.RetrievalCache, DisclosureBoundary.RetrievalCache], guard.Boundaries);
    }

    [Fact]
    public void AddResponseCache_decorates_the_registered_pipeline()
    {
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRagPipeline, NullPipeline>();
        services.AddResponseCache(new ResponseCacheIdentity("prompt-v1", "m"));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        Assert.IsType<ResponseCache>(scope.ServiceProvider.GetRequiredService<IRagPipeline>());
    }

    [Fact]
    public void The_caches_register_one_relay_over_one_invalidator_as_the_publication_observer()
    {
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(new CountingRetriever());
        services.AddSingleton<IRagPipeline, NullPipeline>();
        services.AddRetrievalCache();
        services.AddResponseCache(new ResponseCacheIdentity("prompt-v1", "m"));
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var observer = Assert.Single(provider.GetServices<IPublicationObserver>());

        // The relay evicts through the one invalidator, then broadcasts on the bus (in-process by default).
        Assert.Same(provider.GetRequiredService<CacheInvalidationRelay>(), observer);
        Assert.IsType<InProcessCacheInvalidationBus>(provider.GetRequiredService<ICacheInvalidationBus>());
    }

    [Fact]
    public void AddResponseCache_without_a_pipeline_throws()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(
            () => services.AddResponseCache(new ResponseCacheIdentity("prompt-v1", "m")));
    }

    private static readonly AsyncLocal<SecurityContext?> CurrentSecurity = new();

    private static async Task AskAsync(IServiceProvider provider, RetrievalContext context)
    {
        using var ambient = AmbientRetrievalContextAccessor.Begin(context);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRetriever>().RetrieveAsync("bonus policy", 5);
    }

    private static async Task AskAsync(IServiceProvider provider, SecurityContext security)
    {
        CurrentSecurity.Value = security;
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRetriever>().RetrieveAsync("bonus policy", 5);
    }

    private sealed class CountingRetriever : IRetriever
    {
        public int Calls { get; private set; }
        public string Strategy => "counting";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([]);
        }
    }

    private sealed class CountingGuard : IDisclosureGuard
    {
        public List<DisclosureBoundary> Boundaries { get; } = [];

        public ValueTask<DisclosureResult> AuthorizeAsync(
            DisclosureBoundary boundary, RetrievalContext context, IReadOnlyList<RetrievalResult> candidates,
            CancellationToken cancellationToken = default)
        {
            Boundaries.Add(boundary);
            return ValueTask.FromResult(new DisclosureResult(candidates, [], context, EntitlementsChanged: false));
        }
    }

    private sealed class NullPipeline : IRagPipeline
    {
        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default) =>
            Task.FromResult(new RagResponse("", [], 0, "null"));

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }
}
