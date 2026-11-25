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

## Price table options

The section the chapter's price table binds (excerpt):

```csharp
// from src/SmartDocs.Performance/Cost/TokenPriceTable.cs
public sealed class TokenPricingOptions
{
    public const string SectionName = "SmartDocs:Pricing";

    public string? Version { get; set; }

    public UnknownPriceBehavior UnknownPriceBehavior { get; set; } = UnknownPriceBehavior.Throw;

    public Dictionary<string, DeploymentPriceOptions> Deployments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}
```

## Cache-hit reauthorization

The full check every response and retrieval hit passes before it is served:

```csharp
// from src/SmartDocs.Performance/Caching/CacheReauthorization.cs
public static async ValueTask<bool> PermitsHitAsync(
    ICacheScope scope,
    IDisclosureGuard? guard,
    DisclosureBoundary boundary,
    string layer,
    IReadOnlyList<RetrievalResult> sources,
    CancellationToken cancellationToken)
{
    bool permitted;
    if (guard is null)
    {
        permitted = sources.All(s => scope.Permits(s.Chunk.Metadata));
    }
    else if (scope.Context is { } context)
    {
        var result = await guard.AuthorizeAsync(boundary, context, sources, cancellationToken).ConfigureAwait(false);
        permitted = result.Denied.Count == 0 && result.Permitted.Count == sources.Count;
    }
    else
    {
        permitted = false;
    }

    if (!permitted)
    {
        CacheMetrics.RecordReauthDenied(layer);
    }
    return permitted;
}
```

## The standard resilience handler

Every knob is a named constant of `ResilienceWiring.StandardProfile`, so a test can
assert the wired pipeline:

```csharp
// from src/SmartDocs.Performance/ResilienceWiring.cs
services.AddHttpClient(clientName)
    .AddStandardResilienceHandler(options =>
    {
        options.Retry.MaxRetryAttempts = StandardProfile.MaxRetryAttempts;
        options.Retry.UseJitter = true;
        options.Retry.BackoffType = DelayBackoffType.Exponential;
        options.Retry.ShouldRetryAfterHeader = true; // the default, stated: honor 429/503 Retry-After

        options.AttemptTimeout.Timeout = StandardProfile.AttemptTimeout;

        options.CircuitBreaker.FailureRatio = StandardProfile.CircuitBreakerFailureRatio;
        options.CircuitBreaker.MinimumThroughput = StandardProfile.CircuitBreakerMinimumThroughput;
        options.CircuitBreaker.SamplingDuration = StandardProfile.CircuitBreakerSamplingDuration;
        options.CircuitBreaker.BreakDuration = StandardProfile.CircuitBreakerBreakDuration;

        options.TotalRequestTimeout.Timeout = StandardProfile.TotalRequestTimeout;
```

## Per-tenant admission

`BudgetEnforcingPipeline.Admit` in full: breaker, then rate ceiling, then spend quota.

```csharp
// from src/SmartDocs.Operations/Budgeting/BudgetEnforcingPipeline.cs
private void Admit(string tenant)
{
    var now = _timeProvider.GetUtcNow();

    // 1. Spend circuit-breaker: if open and still cooling down, refuse fast.
    if (_breakerOpenUntil.TryGetValue(tenant, out var openUntil))
    {
        if (now < openUntil)
        {
            throw new BudgetExceededException(tenant, BudgetDenialReason.CircuitOpen);
        }

        // Cool-down elapsed — re-arm by clearing the breaker (only if unchanged).
        _breakerOpenUntil.TryRemove(new KeyValuePair<string, DateTimeOffset>(tenant, openUntil));
    }

    // 2. Rate ceiling (Ch 23 RateLimiter). A burst is refused before the quota
    //    check so an abusive tenant cannot even probe the spend total rapidly.
    if (!_rateLimiter.TryAcquire(tenant, _userAccessor()))
    {
        throw new BudgetExceededException(tenant, BudgetDenialReason.RateLimitExceeded);
    }

    // 3. Hard spend quota over the rolling window. When already at/over quota,
    //    trip the breaker (open it for the cool-down) and refuse.
    if (_ledger.RollingSpend(tenant) >= _policy.SpendQuotaUsd)
    {
        _breakerOpenUntil[tenant] = now + _policy.BreakerCooldown;
        throw new BudgetExceededException(tenant, BudgetDenialReason.SpendQuotaExceeded);
    }
}
```
