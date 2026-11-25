using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;

namespace SmartDocs.IntegrationTests.Postgres;

/// <summary>
/// <see cref="PostgresCacheInvalidationBus"/> against a live PostgreSQL: two instances,
/// each with its own bus connection, cache and tracker, on one channel. A publication in
/// one instance evicts the entry the other stored; a generation move from a third process
/// (the reindex job's <see cref="CacheInvalidationPublisher"/>) evicts every entry. Gated
/// behind <c>RUN_POSTGRES_INTEGRATION=1</c> plus <c>POSTGRES_CONNECTION_STRING</c>; needs
/// no extension and no table. Each run uses its own channel.
/// </summary>
[Trait("Category", "RealPostgres")]
public sealed class PostgresCacheInvalidationBusTests
{
    private const string GateVar = "RUN_POSTGRES_INTEGRATION";
    private const string HowToRun = "set POSTGRES_CONNECTION_STRING to a reachable PostgreSQL";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task A_publication_in_one_instance_evicts_the_entry_another_instance_stored()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");
        var channel = $"sd_itest_cache_{Guid.NewGuid():N}"[..30];
        await using var sourceA = NpgsqlDataSource.Create(connectionString!);
        await using var sourceB = NpgsqlDataSource.Create(connectionString!);
        await using var busA = new PostgresCacheInvalidationBus(sourceA, channel);
        await using var busB = new PostgresCacheInvalidationBus(sourceB, channel);
        var a = new Instance(busA, "api-a");
        var b = new Instance(busB, "api-b");
        await busA.StartAsync(CancellationToken.None);
        await busB.StartAsync(CancellationToken.None);
        await busA.Listening.WaitAsync(Wait);
        await busB.Listening.WaitAsync(Wait);

        await b.StoreAsync("resp:b:1", Row("tenant-a", "doc-1"));
        await b.StoreAsync("resp:b:2", Row("tenant-b", "doc-7"));
        var received = b.NextMessageAsync();
        await a.Relay.OnPublishedAsync(new DocumentPublished(new DocumentKey("g-1", "tenant-a", "doc-1"), "v2", "v1", []));
        var message = await received.WaitAsync(Wait);

        Assert.Equal(("api-a", "doc-1"), (message.Origin, message.DocumentId));
        await WaitUntilAsync(async () => await b.Cache.GetStringAsync("resp:b:1") is null);
        Assert.Equal("cached", await b.Cache.GetStringAsync("resp:b:2"));

        // The reindex job moves the generation: every tracked entry goes.
        await using var jobSource = NpgsqlDataSource.Create(connectionString!);
        var job = new CacheInvalidationPublisher(new PostgresCacheInvalidationBus(jobSource, channel), "reindex");
        await job.OnGenerationActivatedAsync("g-20261125-002");
        await WaitUntilAsync(async () => await b.Cache.GetStringAsync("resp:b:2") is null);
        Assert.Equal(0, b.Tracker.TrackedEntryCount);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the notification did not arrive in time");
            await Task.Delay(50);
        }
    }

    private static DocumentChunk Row(string tenant, string documentId)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title")
        {
            TenantId = tenant,
            DocumentVersion = "v1",
        };
        return new DocumentChunk($"{documentId}#0", documentId, 0, "text", 0, 4, metadata);
    }

    private sealed class Instance
    {
        private readonly ICacheInvalidationBus _bus;

        public Instance(ICacheInvalidationBus bus, string origin)
        {
            _bus = bus;
            Cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
            Tracker = new CachedDependencyTracker();
            Relay = new CacheInvalidationRelay(new CacheInvalidator(Cache, Tracker), bus, origin);
        }

        public IDistributedCache Cache { get; }

        public CachedDependencyTracker Tracker { get; }

        public CacheInvalidationRelay Relay { get; }

        public async Task StoreAsync(string key, DocumentChunk cited)
        {
            Assert.True(Tracker.RegisterEntry(key, [cited]));
            await Cache.SetStringAsync(key, "cached");
        }

        public Task<CacheInvalidationMessage> NextMessageAsync()
        {
            var next = new TaskCompletionSource<CacheInvalidationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            IDisposable? subscription = null;
            subscription = _bus.Subscribe((m, _) =>
            {
                if (next.TrySetResult(m))
                {
                    subscription?.Dispose();
                }
                return ValueTask.CompletedTask;
            });
            return next.Task;
        }
    }
}
