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
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Performance;

/// <summary>A cache hit must be distinguishable from a miss, in the response and in metrics.</summary>
[Collection(CacheMetricsGroup.Name)]
public sealed class CacheObservabilityTests
{
    private static readonly ICacheScope Scope = new SecurityContextCacheScope(new SecurityContext("Internal"));

    private static MemoryDistributedCache NewCache() =>
        new(Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task ResponseCache_hit_is_marked_in_the_strategy_and_latency_is_not_the_original()
    {
        var inner = new FixedPipeline(new RagResponse("answer", [], LatencyMs: 1234, Strategy: "dense"));
        var cache = new ResponseCache(inner, NewCache(), Scope, new ResponseCacheIdentity("prompt-v1", "m"));

        var miss = await cache.AskAsync("q");
        var hit = await cache.AskAsync("q");

        Assert.Equal("dense", miss.Strategy);
        Assert.Equal("cached:dense", hit.Strategy);
        Assert.NotEqual(1234, hit.LatencyMs);
    }

    [Fact]
    public async Task Lookups_are_counted_with_layer_and_outcome_tags()
    {
        var outcomes = new List<(string Layer, string Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "SmartDocs.Cache" && instrument.Name == "smartdocs.cache.lookups")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string layer = "", outcome = "";
            foreach (var tag in tags)
            {
                if (tag.Key == "cache.layer")
                {
                    layer = (string)tag.Value!;
                }
                else if (tag.Key == "cache.outcome")
                {
                    outcome = (string)tag.Value!;
                }
            }
            lock (outcomes) { outcomes.Add((layer, outcome)); }
        });
        listener.Start();

        var retrieval = new RetrievalCache(new EmptyRetriever(), NewCache(), Scope);
        await retrieval.RetrieveAsync("observable-q", topK: 3);
        await retrieval.RetrieveAsync("observable-q", topK: 3);
        var bypassed = new RetrievalCache(new EmptyRetriever(), NewCache(), BypassCacheScope.Instance);
        await bypassed.RetrieveAsync("observable-q", topK: 3);

        Assert.Contains(("retrieval", "miss"), outcomes);
        Assert.Contains(("retrieval", "hit"), outcomes);
        Assert.Contains(("retrieval", "bypass"), outcomes);
    }

    private sealed class FixedPipeline : IRagPipeline
    {
        private readonly RagResponse _response;
        public FixedPipeline(RagResponse response) => _response = response;
        public Task<RagResponse> AskAsync(string question, CancellationToken ct = default) => Task.FromResult(_response);

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }

    private sealed class EmptyRetriever : IRetriever
    {
        public string Strategy => "empty";
        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([]);
    }
}

/// <summary>Serializes tests that listen to the process-wide cache meter.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CacheMetricsGroup
{
    public const string Name = "cache-metrics";
}
