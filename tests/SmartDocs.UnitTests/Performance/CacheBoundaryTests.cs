using System.Diagnostics.Metrics;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Performance.Observability;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// The RetrievalCache and ResponseCache boundaries (§5.2, §5.4): every hit of the
/// response, retrieval and query caches is reauthorized through the
/// <see cref="IDisclosureGuard"/>. A denial is a miss that evicts the entry and counts
/// <c>smartdocs.cache.reauth_denied</c>; nothing is written while the entitlements
/// have changed since the request's context was built. Both sides of the revocation
/// TTL are asserted.
/// </summary>
[Collection(CacheMetricsGroup.Name)]
public sealed class CacheBoundaryTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    [Fact]
    public async Task RetrievalCache_hit_is_served_inside_the_TTL_and_denied_and_evicted_after_it()
    {
        var setup = await BoundaryWorld.CreateAsync(Ttl);
        using var denied = new ReauthDeniedListener();
        var recording = new RecordingDistributedCache(NewCache());
        var cache = new RetrievalCache(setup.Retriever, recording, setup.Scope, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        Assert.Single(await cache.RetrieveAsync("budget", 3));
        setup.World.Entitlements.Revoke("tenant-a", "alice", "finance");

        setup.Time.Advance(Ttl - TimeSpan.FromSeconds(1));
        Assert.Single(await cache.RetrieveAsync("budget", 3));            // inside the TTL: still served
        Assert.Equal(1, setup.Retriever.Calls);

        setup.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(await cache.RetrieveAsync("budget", 3));             // after it: denied, then a miss
        Assert.Equal(2, setup.Retriever.Calls);
        Assert.Contains(Assert.Single(recording.SetKeys), recording.RemovedKeys);
        Assert.Contains("retrieval", denied.Layers);
    }

    [Fact]
    public async Task ResponseCache_hit_is_served_inside_the_TTL_and_denied_and_evicted_after_it()
    {
        var setup = await BoundaryWorld.CreateAsync(Ttl);
        using var denied = new ReauthDeniedListener();
        var recording = new RecordingDistributedCache(NewCache());
        var pipeline = new SourcesPipeline(setup.Retriever);
        var cache = new ResponseCache(pipeline, recording, setup.Scope, Identity, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        await cache.AskAsync("budget");
        setup.World.Entitlements.Revoke("tenant-a", "alice", "finance");

        setup.Time.Advance(Ttl - TimeSpan.FromSeconds(1));
        var inside = await cache.AskAsync("budget");
        Assert.StartsWith(ResponseCache.HitStrategyPrefix, inside.Strategy, StringComparison.Ordinal);

        setup.Time.Advance(TimeSpan.FromSeconds(2));
        var after = await cache.AskAsync("budget");
        Assert.Equal("sources", after.Strategy);
        Assert.Empty(after.Sources);
        Assert.DoesNotContain("budget 2026", after.Answer, StringComparison.Ordinal);
        Assert.Equal(2, pipeline.Calls);
        Assert.Contains(Assert.Single(recording.SetKeys), recording.RemovedKeys);
        Assert.Contains("response", denied.Layers);
    }

    [Fact]
    public async Task ResponseCache_streamed_hit_is_reauthorized_before_it_is_replayed()
    {
        var setup = await BoundaryWorld.CreateAsync(TimeSpan.Zero);
        var pipeline = new SourcesPipeline(setup.Retriever);
        var cache = new ResponseCache(pipeline, NewCache(), setup.Scope, Identity, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        await cache.AskAsync("budget");
        setup.World.Entitlements.Revoke("tenant-a", "alice", "finance");

        var replayed = new List<RagStreamEvent>();
        await foreach (var ev in cache.AskStreamingAsync("budget"))
        {
            replayed.Add(ev);
        }

        Assert.Equal(1, pipeline.StreamCalls);   // the hit was refused; the inner pipeline streamed
        Assert.DoesNotContain(replayed, e => e.Sources is { Count: > 0 });
    }

    [Fact]
    public async Task QueryCache_hit_is_served_inside_the_TTL_and_denied_and_evicted_after_it()
    {
        var setup = await BoundaryWorld.CreateAsync(Ttl);
        using var denied = new ReauthDeniedListener();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new QueryCache(memory, setup.Scope, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        var answer = new RagResponse("budget 2026", [Hit(setup.Budget)], 1, "dense");
        await cache.SetAsync("budget", answer);
        Assert.Same(answer, await cache.TryGetAsync("budget"));
        setup.World.Entitlements.Revoke("tenant-a", "alice", "finance");

        setup.Time.Advance(Ttl - TimeSpan.FromSeconds(1));
        Assert.Same(answer, await cache.TryGetAsync("budget"));

        setup.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(await cache.TryGetAsync("budget"));
        Assert.Equal(0, memory.Count);   // evicted
        Assert.Contains("query", denied.Layers);
    }

    [Fact]
    public async Task Nothing_is_written_while_the_entitlements_have_changed()
    {
        // Revoking an unrelated grant changes the policy version: the evidence is still
        // permitted, but the request's partition key no longer describes the caller.
        var setup = await BoundaryWorld.CreateAsync(TimeSpan.Zero, "finance", "hr");
        var recording = new RecordingDistributedCache(NewCache());
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var retrieval = new RetrievalCache(setup.Retriever, recording, setup.Scope, guard: setup.World.Guard);
        var pipeline = new SourcesPipeline(setup.Retriever);
        var response = new ResponseCache(pipeline, recording, setup.Scope, Identity, guard: setup.World.Guard);
        var query = new QueryCache(memory, setup.Scope, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        setup.World.Entitlements.Revoke("tenant-a", "alice", "hr");

        Assert.Single(await retrieval.RetrieveAsync("budget", 3));
        Assert.Single((await response.AskAsync("budget")).Sources);
        await foreach (var _ in response.AskStreamingAsync("budget streamed"))
        {
        }
        await query.SetAsync("budget", new RagResponse("budget 2026", [Hit(setup.Budget)], 1, "dense"));

        Assert.Empty(recording.SetKeys);
        Assert.Equal(0, memory.Count);
        Assert.Single(await retrieval.RetrieveAsync("budget", 3));
        Assert.Equal(4, setup.Retriever.Calls);   // retrieval twice, AskAsync once, the stream once: nothing was served from a cache
    }

    [Fact]
    public async Task A_hit_whose_document_was_republished_is_denied_as_unpublished()
    {
        var setup = await BoundaryWorld.CreateAsync(TimeSpan.Zero);
        var cache = new RetrievalCache(setup.Retriever, NewCache(), setup.Scope, guard: setup.World.Guard);

        using var request = AmbientRetrievalContextAccessor.Begin(setup.Alice);
        var first = Assert.Single(await cache.RetrieveAsync("budget", 3));

        // A new version is published: the cached row is now superseded.
        await setup.World.PublishAsync("tenant-a", "doc-fin", "budget 2027", Axis(0), group: "finance");
        var second = await cache.RetrieveAsync("budget", 3);

        Assert.Equal(2, setup.Retriever.Calls);
        Assert.DoesNotContain(second, r => r.Chunk.Metadata.DocumentVersion == first.Chunk.Metadata.DocumentVersion);
    }

    [Fact]
    public async Task With_a_guard_but_no_context_the_caches_bypass()
    {
        var setup = await BoundaryWorld.CreateAsync(TimeSpan.Zero);
        var recording = new RecordingDistributedCache(NewCache());
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var stamped = new FixedRetriever(Hit(setup.Budget));
        var forged = new PartitionWithoutContextScope();
        var retrieval = new RetrievalCache(stamped, recording, forged, guard: setup.World.Guard);
        var response = new ResponseCache(new SourcesPipeline(stamped), recording, forged, Identity, guard: setup.World.Guard);
        var query = new QueryCache(memory, forged, guard: setup.World.Guard);

        await retrieval.RetrieveAsync("budget", 3);
        await retrieval.RetrieveAsync("budget", 3);
        await response.AskAsync("budget");
        await query.SetAsync("budget", new RagResponse("x", [Hit(setup.Budget)], 1, "dense"));

        Assert.Empty(recording.Keys);
        Assert.Equal(0, memory.Count);
        Assert.Null(await query.TryGetAsync("budget"));
        Assert.Equal(3, stamped.Calls);
    }

    [Fact]
    public async Task Another_tenants_entry_under_a_shared_partition_is_denied_on_hit()
    {
        // A mis-derived partition (here: forced equal) must not leak: the guard sees the
        // cached row is tenant-a's and the caller is tenant-b's.
        var setup = await BoundaryWorld.CreateAsync(TimeSpan.Zero);
        var bob = setup.World.Grant("tenant-b", "bob", "Internal", "finance");
        var shared = NewCache();
        var scope = new SharedPartitionScope(setup.World.Accessor);
        var cache = new RetrievalCache(new FixedRetriever(Hit(setup.Budget)), shared, scope, guard: setup.World.Guard);
        using (AmbientRetrievalContextAccessor.Begin(setup.Alice))
        {
            Assert.Single(await cache.RetrieveAsync("budget", 3));
        }

        var bobsRetriever = new FixedRetriever();
        var bobsCache = new RetrievalCache(bobsRetriever, shared, scope, guard: setup.World.Guard);
        using (AmbientRetrievalContextAccessor.Begin(bob))
        {
            Assert.Empty(await bobsCache.RetrieveAsync("budget", 3));
        }

        Assert.Equal(1, bobsRetriever.Calls);
        Assert.Contains(setup.World.Alerts.Incidents, i => i.Kind == "tenant-leak-prevented");
    }

    [Fact]
    public void The_sync_QueryCache_path_refuses_to_run_with_a_guard()
    {
        var guard = new MetadataDisclosureGuard();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new QueryCache(memory, CacheTestScopes.Internal, guard: guard);

        Assert.Throws<InvalidOperationException>(() => cache.TryGet("q", out _));
        Assert.Throws<InvalidOperationException>(() => cache.Set("q", new RagResponse("a", [], 1, "s")));
    }

    private static MemoryDistributedCache NewCache() => new(Options.Create(new MemoryDistributedCacheOptions()));

    /// <summary>One published, finance-only row of tenant-a behind the real authorized store.</summary>
    private sealed record BoundaryWorld(
        AuthorizationWorld World, MutableTimeProvider Time, RetrievalContext Alice, DocumentChunk Budget,
        StoreRetriever Retriever, ICacheScope Scope)
    {
        public static async Task<BoundaryWorld> CreateAsync(TimeSpan ttl, params string[] groups)
        {
            var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
            var world = new AuthorizationWorld(ttl, time);
            var alice = world.Grant("tenant-a", "alice", "Internal", groups.Length == 0 ? ["finance"] : groups);
            var budget = await world.PublishAsync("tenant-a", "doc-fin", "budget 2026", Axis(0), group: "finance");
            var retriever = new StoreRetriever(new AuthorizedVectorStore(world.Store, world.Accessor, world.Guard));
            return new BoundaryWorld(world, time, alice, budget, retriever, new RetrievalContextCacheScope(world.Accessor));
        }
    }

    /// <summary>A dense retriever with a fixed query vector over the authorized store.</summary>
    private sealed class StoreRetriever(IVectorStore store) : IRetriever
    {
        public int Calls { get; private set; }
        public string Strategy => "store";

        public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken ct = default)
        {
            Calls++;
            return await store.SearchAsync(Axis(0), topK, cancellationToken: ct);
        }
    }

    private sealed class FixedRetriever(params RetrievalResult[] results) : IRetriever
    {
        public int Calls { get; private set; }
        public string Strategy => "fixed";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<RetrievalResult>>(results);
        }
    }

    /// <summary>A pipeline whose answer quotes the retrieved text.</summary>
    private sealed class SourcesPipeline(IRetriever retriever) : IRagPipeline
    {
        public int Calls { get; private set; }
        public int StreamCalls { get; private set; }

        public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
        {
            Calls++;
            var sources = await retriever.RetrieveAsync(question, 3, ct);
            return new RagResponse(string.Join(" | ", sources.Select(s => s.Chunk.Text)), sources, 1, "sources");
        }

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            StreamCalls++;
            var sources = await retriever.RetrieveAsync(question, 3, ct);
            yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: sources);
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: string.Join(" | ", sources.Select(s => s.Chunk.Text)));
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }

    /// <summary>A scope that claims a partition but has no context.</summary>
    private sealed class PartitionWithoutContextScope : ICacheScope
    {
        public string? PartitionKey => "forged";
        public RetrievalContext? Context => null;
        public bool Permits(DocumentMetadata metadata) => true;
    }

    /// <summary>The ambient context, under one partition shared by every caller (a mis-derived key).</summary>
    private sealed class SharedPartitionScope(IRetrievalContextAccessor accessor) : ICacheScope
    {
        public string? PartitionKey => accessor.Current is null ? null : "shared";
        public RetrievalContext? Context => accessor.Current;
        public bool Permits(DocumentMetadata metadata) => true;
    }

    /// <summary>Collects the cache layers on <c>smartdocs.cache.reauth_denied</c>.</summary>
    private sealed class ReauthDeniedListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<string> _layers = [];

        public ReauthDeniedListener()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == CacheMetrics.MeterName && instrument.Name == CacheMetrics.ReauthDeniedInstrument)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "cache.layer")
                    {
                        lock (_layers)
                        {
                            _layers.Add((string)tag.Value!);
                        }
                    }
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<string> Layers
        {
            get
            {
                lock (_layers)
                {
                    return [.. _layers];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
