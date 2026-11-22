# Chapter 24 reference: performance registration, policies and telemetry types

Companion to *Latency, Cost, Caching, and Backpressure* (Chapter 24 of the second
edition). The chapter keeps the cache-key rule, the single retry layer and the
admission order; this page keeps the lower-level listings that moved out of it.
Every listing is an excerpt of the file named in its header.

## Price options

```csharp
// from src/SmartDocs.Performance/Cost/TokenPriceTable.cs
public sealed class DeploymentPriceOptions
{
    public double? InputPerMillionTokens { get; set; }

    public double? CachedInputPerMillionTokens { get; set; }

    public double? OutputPerMillionTokens { get; set; }

    public double? EmbeddingPerMillionTokens { get; set; }

    public DateOnly? PriceDate { get; set; }

    public string? Source { get; set; }
}
```

## Registering the cache decorators

Both caches register as scoped decorators over the existing registration and wire
publication-driven invalidation:

```csharp
// from src/SmartDocs.Performance/Caching/CachingRegistration.cs
public static IServiceCollection AddResponseCache(
    this IServiceCollection services,
    ResponseCacheIdentity identity,
    TimeSpan? ttl = null)
{
    // ...
    services.AddSmartDocsCacheScope();
    AddPublicationInvalidation(services);
    var innerKey = Decorate<IRagPipeline>(services, nameof(AddResponseCache));
    services.AddScoped<IRagPipeline>(sp => new ResponseCache(
        sp.GetRequiredKeyedService<IRagPipeline>(innerKey),
        // ... cache, scope, identity, ttl, tracker, guard
        sp.GetService<IDisclosureGuard>()));
    return services;
}
```

`Decorate` moves the existing registration under a private service key, keeping
its lifetime. `AddRetrievalCache(services, ttl)` does the same for `IRetriever`
(five-minute default TTL).

Publication-driven invalidation evicts only in the process that publishes; see
the "No cross-process cache eviction" row of `docs/production-readiness.md`.

## Polly v8 pipelines, by hand

```csharp
// from src/SmartDocs.Performance/PollyPolicies.cs
public static ResiliencePipeline LlmApi() =>
    new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromSeconds(1),
            ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
        })
        .AddCircuitBreaker(new CircuitBreakerStrategyOptions
        {
            FailureRatio = 0.5,
            SamplingDuration = TimeSpan.FromSeconds(30),
            MinimumThroughput = 5,
            BreakDuration = TimeSpan.FromSeconds(20),
            ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
        })
        .AddTimeout(TimeSpan.FromSeconds(30))
        .Build();
```

`VectorDb()` and `GraphDb()` use shorter linear retries and tighter timeouts. In
production the standard resilience handler on the named `HttpClient`
(`ResilienceWiring.StandardProfile`) is the one retry layer; these hand-built
pipelines are the teaching version.

## Pipeline spans

```csharp
// from src/SmartDocs.Performance/Observability/PipelineActivitySource.cs
public static class PipelineActivitySource
{
    public const string SourceName = "SmartDocs.Pipeline";

    public static readonly ActivitySource Source = new(SourceName);

    public static Activity? StartRetrieve() => StartStage("rag.retrieve");

    // ... StartAugment, StartGenerate

    public static Activity? StartStage(string stageName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stageName);
        return Source.StartActivity(stageName, ActivityKind.Internal);
    }
}
```

`StartAugment()` and `StartGenerate()` start `rag.augment` and `rag.generate`.

## Cost decorator construction

```csharp
// from src/SmartDocs.Performance/Cost/CostTrackingChatClient.cs
public CostTrackingChatClient(
    IChatClient inner,
    string tenant,
    TokenPriceTable priceTable,
    string deployment,
    ILogger? logger = null)
    : base(inner)
{
    // ...
    if (priceTable.TryGetChatPricing(deployment, out var pricing))
    {
        _pricing = pricing;
    }
    else if (priceTable.UnknownPriceBehavior == UnknownPriceBehavior.Throw)
    {
        _pricing = priceTable.GetRequiredChatPricing(deployment); // throws with a precise message
    }
    else
    {
        CostLog.UnknownPrice(logger, deployment, priceTable.Version);
    }
}
```
