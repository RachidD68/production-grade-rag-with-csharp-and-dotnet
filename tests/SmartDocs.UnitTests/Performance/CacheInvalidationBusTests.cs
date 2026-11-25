using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// Cross-instance cache invalidation: a publication observed by one instance evicts the
/// entries every other instance stored, through an <see cref="ICacheInvalidationBus"/>.
/// Two "instances" here are two trackers and two caches over one in-process bus; the
/// PostgreSQL bus has a gated live test in SmartDocs.IntegrationTests.
/// </summary>
public sealed class CacheInvalidationBusTests
{
    [Fact]
    public async Task A_publication_in_one_instance_evicts_the_entry_another_instance_stored()
    {
        var bus = new InProcessCacheInvalidationBus();
        var a = new Instance(bus, "api-a");
        var b = new Instance(bus, "api-b");
        await a.StoreAsync("resp:a:1", Row("tenant-a", "doc-1", "v1"));
        await b.StoreAsync("resp:b:1", Row("tenant-a", "doc-1", "v1"));
        await b.StoreAsync("resp:b:other-tenant", Row("tenant-b", "doc-1", "v1"));

        await a.Relay.OnPublishedAsync(Published("tenant-a", "doc-1", Row("tenant-a", "doc-1", "v1").StorageKey));

        Assert.Null(await a.Cache.GetStringAsync("resp:a:1"));
        Assert.Null(await b.Cache.GetStringAsync("resp:b:1"));
        // Another tenant's entry for the same document id stays.
        Assert.Equal("cached", await b.Cache.GetStringAsync("resp:b:other-tenant"));
    }

    [Fact]
    public async Task A_relay_ignores_its_own_echo_and_still_evicts_locally_once()
    {
        var bus = new InProcessCacheInvalidationBus();
        var a = new Instance(bus, "api-a");
        var seen = new List<CacheInvalidationMessage>();
        using var spy = bus.Subscribe((m, _) => { seen.Add(m); return ValueTask.CompletedTask; });
        await a.StoreAsync("resp:a:1", Row("tenant-a", "doc-1", "v1"));

        await a.Relay.OnPublishedAsync(Published("tenant-a", "doc-1"));

        Assert.Null(await a.Cache.GetStringAsync("resp:a:1"));
        var message = Assert.Single(seen);
        Assert.Equal((CacheInvalidationKind.DocumentPublished, "api-a", "tenant-a", "doc-1"), (message.Kind, message.Origin, message.TenantId, message.DocumentId));
    }

    [Fact]
    public async Task A_generation_move_evicts_every_tracked_entry_in_every_instance()
    {
        var bus = new InProcessCacheInvalidationBus();
        var a = new Instance(bus, "api-a");
        var b = new Instance(bus, "api-b");
        await b.StoreAsync("resp:b:1", Row("tenant-a", "doc-1", "v1"));
        await b.StoreAsync("resp:b:2", Row("tenant-b", "doc-9", "v3"));
        var reindexJob = new CacheInvalidationPublisher(bus, "reindex");

        await reindexJob.OnGenerationActivatedAsync("g-20261125-002");

        Assert.Null(await b.Cache.GetStringAsync("resp:b:1"));
        Assert.Null(await b.Cache.GetStringAsync("resp:b:2"));
        Assert.Equal(0, b.Tracker.TrackedEntryCount);
        Assert.Equal(0, a.Tracker.TrackedEntryCount);
    }

    [Fact]
    public async Task The_reindex_job_publishing_a_document_reaches_an_api_instance()
    {
        var bus = new InProcessCacheInvalidationBus();
        var api = new Instance(bus, "api-a");
        await api.StoreAsync("retr:1", Row("tenant-a", "doc-2", "v1"));

        await new CacheInvalidationPublisher(bus).OnPublishedAsync(Published("tenant-a", "doc-2"));

        Assert.Null(await api.Cache.GetStringAsync("retr:1"));
    }

    [Fact]
    public void A_message_round_trips_on_the_wire_and_an_oversized_one_drops_its_keys()
    {
        var keys = Enumerable.Range(0, 400).Select(i => new StorageKey("tenant-a", $"doc-1#{i}", "v1")).ToArray();
        var message = new CacheInvalidationMessage(CacheInvalidationKind.DocumentPublished, "api-a", "tenant-a", "doc-1", keys);

        var full = CacheInvalidationMessage.FromWire(message.ToWire());
        var trimmed = CacheInvalidationMessage.FromWire(message.ToWire(PostgresCacheInvalidationBus.MaxPayloadBytes));

        Assert.Equal(keys, full.SupersededStorageKeys);
        Assert.Null(trimmed.SupersededStorageKeys);
        Assert.Equal(("tenant-a", "doc-1", "api-a"), (trimmed.TenantId, trimmed.DocumentId, trimmed.Origin));
        Assert.Equal(new StorageKey(null, "c#0", null), Assert.Single(CacheInvalidationMessage.FromWire(
            new CacheInvalidationMessage(CacheInvalidationKind.DocumentPublished, "o", null, "c", [new StorageKey(null, "c#0", null)]).ToWire()).SupersededStorageKeys!));
        Assert.Throws<System.Text.Json.JsonException>(() => CacheInvalidationMessage.FromWire("{\"kind\":\"Resync\"}"));
    }

    [Fact]
    public void Configuration_selects_the_bus()
    {
        static IServiceCollection With(params (string Key, string Value)[] settings)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
                .Build();
            return new ServiceCollection().AddCacheInvalidationBus(configuration);
        }

        using (var provider = With().BuildServiceProvider())
        {
            Assert.IsType<InProcessCacheInvalidationBus>(provider.GetRequiredService<ICacheInvalidationBus>());
        }
        var postgres = With(("SmartDocs:Cache:Invalidation:Bus", "postgres"),
            ("SmartDocs:Cache:Invalidation:Postgres:ConnectionString", "Host=localhost;Database=never-opened"),
            ("SmartDocs:Cache:Invalidation:Postgres:Channel", "sd_cache_test"));
        using (var provider = postgres.BuildServiceProvider())
        {
            var bus = Assert.IsType<PostgresCacheInvalidationBus>(provider.GetRequiredService<ICacheInvalidationBus>());
            Assert.Equal("sd_cache_test", bus.Channel);
        }
        Assert.Contains(postgres, d => d.ServiceType == typeof(IHostedService));
        Assert.Throws<InvalidOperationException>(() => With(("SmartDocs:Cache:Invalidation:Bus", "postgres")));
        Assert.Throws<InvalidOperationException>(() => With(("SmartDocs:Cache:Invalidation:Bus", "redis")));
    }

    [Fact]
    public void The_postgres_bus_listens_on_a_quoted_channel_and_refuses_a_truncated_one()
    {
        Assert.Equal("LISTEN \"smartdocs_cache_invalidation\"", PostgresCacheInvalidationBus.ListenSql(PostgresCacheInvalidationBus.DefaultChannel));
        using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=localhost;Database=never-opened");
        Assert.Throws<ArgumentException>(() => new PostgresCacheInvalidationBus(dataSource, new string('c', 64)));
    }

    private static DocumentChunk Row(string tenant, string documentId, string version)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Title")
        {
            TenantId = tenant,
            DocumentVersion = version,
        };
        return new DocumentChunk($"{documentId}#0", documentId, 0, "text", 0, 4, metadata);
    }

    private static DocumentPublished Published(string tenant, string documentId, params StorageKey[] superseded) =>
        new(new DocumentKey("g-1", tenant, documentId), "v2", "v1", superseded);

    /// <summary>One API instance: its own cache, tracker, invalidator and relay on the shared bus.</summary>
    private sealed class Instance
    {
        public Instance(ICacheInvalidationBus bus, string origin)
        {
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
    }
}
