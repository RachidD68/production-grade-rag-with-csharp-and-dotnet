using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Performance;

/// <summary>DI helpers compose scoped, partitioned caches over the existing registrations.</summary>
public sealed class CachingRegistrationTests
{
    [Fact]
    public async Task AddRetrievalCache_partitions_by_the_request_security_context_and_keeps_a_singleton_inner()
    {
        var inner = new CountingRetriever();
        var services = new ServiceCollection();
        services.AddDistributedMemoryCache();
        services.AddSingleton<IRetriever>(_ => inner);
        services.AddScoped(_ => CurrentSecurity.Value!);
        services.AddRetrievalCache();

        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await AskAsync(provider, new SecurityContext("Confidential"));
        await AskAsync(provider, new SecurityContext("Confidential")); // same partition: hit
        await AskAsync(provider, new SecurityContext("Internal"));     // other partition: miss

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task Without_a_registered_security_context_every_lookup_bypasses()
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
    public void AddResponseCache_without_a_pipeline_throws()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(
            () => services.AddResponseCache(new ResponseCacheIdentity("prompt-v1", "m")));
    }

    private static readonly AsyncLocal<SecurityContext?> CurrentSecurity = new();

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
