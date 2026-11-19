using Microsoft.Extensions.DependencyInjection;
using Polly;
using SmartDocs.Core.DependencyInjection;

namespace SmartDocs.Performance;

/// <summary>
/// The DI-idiomatic resilience path (Ch 21, §"resilience"). <see cref="PollyPolicies"/>
/// hand-builds a Polly v8 pipeline so you can see what is inside; this helper is
/// the one-liner you actually ship: <c>AddStandardResilienceHandler()</c> from
/// <c>Microsoft.Extensions.Http.Resilience</c> wraps a typed/named
/// <see cref="HttpClient"/> with the standard pipeline — rate limiter, total-request
/// timeout, retry, circuit breaker, and per-attempt timeout — in the correct order.
/// Both exist on purpose: the hand-rolled builder teaches the mechanics, this
/// teaches the production default. (<c>Microsoft.Extensions.Http.Polly</c> is
/// deprecated; this is its replacement.)
/// </summary>
public static class ResilienceWiring
{
    /// <summary>
    /// The Ch 25 production resilience profile for the Azure OpenAI + embedding
    /// HTTP clients. These are the exact knobs the chapter's "Surviving the
    /// provider" section sets; they are surfaced as constants so a unit test can
    /// assert the wired pipeline matches the manuscript, and so a reader can see
    /// every number in one place.
    /// </summary>
    public static class StandardProfile
    {
        /// <summary>Retry attempts after the initial try (<c>Retry.MaxRetryAttempts</c>).</summary>
        public const int MaxRetryAttempts = 4;

        /// <summary>Per-attempt timeout — each individual try is abandoned after this.</summary>
        public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The circuit-breaker failure ratio that trips the breaker (0.5 = 50%).
        /// Half the sampled attempts failing with a transient status (408, 429, 5xx)
        /// or a transport exception means the provider is degraded, not unlucky.
        /// </summary>
        public const double CircuitBreakerFailureRatio = 0.5;

        /// <summary>
        /// The minimum number of attempts the breaker must sample inside
        /// <see cref="CircuitBreakerSamplingDuration"/> before the
        /// <see cref="CircuitBreakerFailureRatio"/> is allowed to open it.
        /// <para>
        /// The framework default is 100, sized for high-traffic microservices. A RAG
        /// API makes far fewer provider calls than that per minute, so with the
        /// default the breaker almost never opens and every request keeps hammering
        /// a provider that is already failing. 10 is low enough to trip during a
        /// real outage at RAG call rates and high enough that two or three unlucky
        /// calls do not open it. The breaker sits inside the retry strategy, so it
        /// counts attempts: with <see cref="MaxRetryAttempts"/> = 4, two fully
        /// failed logical requests (5 attempts each) are enough to open it.
        /// </para>
        /// </summary>
        public const int CircuitBreakerMinimumThroughput = 10;

        /// <summary>
        /// How long the breaker stays open before letting one probe request through
        /// (half-open). 15 s is short enough that a recovered provider is used again
        /// quickly, and long enough to shed load from one that is throttling us.
        /// The framework default is 5 s.
        /// </summary>
        public static readonly TimeSpan CircuitBreakerBreakDuration = TimeSpan.FromSeconds(15);

        /// <summary>
        /// The rolling window the breaker samples failures over. The standard
        /// options validator requires this to be at least twice
        /// <see cref="AttemptTimeout"/>; with a 30 s attempt timeout the floor is
        /// 60 s, so this is set to 60 s (the chapter calls for "30 s sampling" but
        /// the framework clamps the minimum — see the XML remark on
        /// <see cref="AddResilientLlmHttpClient"/>).
        /// </summary>
        public static readonly TimeSpan CircuitBreakerSamplingDuration = TimeSpan.FromSeconds(60);

        /// <summary>The overall budget for one logical request including all retries.</summary>
        public static readonly TimeSpan TotalRequestTimeout = TimeSpan.FromSeconds(100);
    }

    /// <summary>
    /// Register a named <see cref="HttpClient"/> for an LLM provider with the
    /// standard resilience pipeline attached. The returned
    /// <see cref="IHttpClientFactory"/> client (resolved by
    /// <paramref name="clientName"/>) is the resilient transport to hand to the
    /// provider SDK / <c>IChatClient</c>. It also registers a
    /// <see cref="LlmTransportRegistration"/> for the name, so
    /// <c>AddSmartDocsCore</c> actually routes the provider client through it
    /// (<c>llm</c> for chat, <c>embeddings</c> for embeddings) and disables the
    /// SDK's own retries — one retry layer, not two.
    ///
    /// <para>
    /// The pipeline is configured to the Ch 25 <see cref="StandardProfile"/>:
    /// 4 retries with jitter on an exponential backoff (a <c>Retry-After</c> header
    /// from the provider wins over the computed delay), a 30-second per-attempt
    /// timeout, a circuit breaker that opens when at least 50% of at least 10
    /// sampled attempts in a 60-second window fail and then stays open for 15
    /// seconds, and a 100-second total-request budget. One caveat the framework enforces: the
    /// breaker's <c>SamplingDuration</c> must be ≥ 2× the attempt timeout, so the
    /// chapter's "30 s sampling" is clamped up to 60 s — anything lower fails the
    /// built-in options validation.
    /// </para>
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="clientName">The logical name of the HttpClient. Defaults to <c>llm</c>.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddResilientLlmHttpClient(
        this IServiceCollection services,
        string clientName = "llm")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);

        // The whole point: one call wires rate limiter + total timeout + retry +
        // circuit breaker + per-attempt timeout (Polly v8) onto the client, here
        // pinned to the production profile rather than the framework defaults.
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
            });

        // One marker per client name (TryAddEnumerable would treat two marker
        // instances of the same type as duplicates, so compare names instead).
        var alreadyMarked = services.Any(d =>
            d.ServiceType == typeof(LlmTransportRegistration)
            && d.ImplementationInstance is LlmTransportRegistration r
            && r.ClientName == clientName);
        if (!alreadyMarked)
        {
            services.AddSingleton(new LlmTransportRegistration(clientName));
        }

        return services;
    }
}
