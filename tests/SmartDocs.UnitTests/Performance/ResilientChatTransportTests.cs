using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly.CircuitBreaker;
using SmartDocs.Core.DependencyInjection;
using SmartDocs.Performance;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// End-to-end behaviour of the shipped resilience profile, driven through the real
/// <see cref="IChatClient"/> that <c>AddSmartDocsCore</c> builds once
/// <c>AddResilientLlmHttpClient("llm")</c> is registered. A fake primary handler
/// stands in for Azure OpenAI, so every attempt that reaches the wire is counted.
/// </summary>
public sealed class ResilientChatTransportTests
{
    private const string ChatCompletionJson = """
        {"id":"chatcmpl-1","object":"chat.completion","created":1730000000,"model":"gpt-test",
         "choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}
        """;

    private const string BusyJson = """{"error":{"message":"busy"}}""";

    [Fact]
    public async Task A_429_with_Retry_After_then_a_200_takes_exactly_two_attempts()
    {
        var handler = new ScriptedHandler(
            Respond(HttpStatusCode.TooManyRequests, BusyJson, retryAfterSeconds: 1),
            Respond(HttpStatusCode.OK, ChatCompletionJson));
        var chat = BuildChatClient(handler);

        var response = await chat.GetResponseAsync("hi");

        // One retry layer: the standard resilience handler retries once after the
        // Retry-After delay; the OpenAI SDK's own retry policy is disabled, so it adds
        // no attempts of its own (two stacked layers would show 3+ attempts here).
        Assert.Equal("hello", response.Text);
        Assert.Equal(2, handler.Attempts);
    }

    [Fact]
    public async Task The_breaker_opens_after_the_configured_minimum_throughput_of_failures()
    {
        // Every attempt is a 503 with Retry-After: 0, so retries fire immediately.
        var handler = new ScriptedHandler(() => Respond(HttpStatusCode.ServiceUnavailable, BusyJson, retryAfterSeconds: 0)());
        var chat = BuildChatClient(handler);

        // The breaker sits inside the retry strategy, so it counts attempts, not calls.
        // Keep calling until MinimumThroughput failed attempts have been sampled
        // (100% failures, above the 50% ratio); each logical call makes at most
        // 1 + MaxRetryAttempts attempts.
        var profile = ResilienceWiring.StandardProfile.CircuitBreakerMinimumThroughput;
        var callsNeeded = (int)Math.Ceiling(profile / (double)(1 + ResilienceWiring.StandardProfile.MaxRetryAttempts));
        Exception? last = null;
        for (var i = 0; i < callsNeeded; i++)
        {
            last = await Assert.ThrowsAnyAsync<Exception>(() => chat.GetResponseAsync("hi"));
        }

        Assert.True(
            handler.Attempts >= profile,
            $"expected at least {profile} attempts before the breaker opened, saw {handler.Attempts}");
        Assert.True(
            handler.Attempts <= callsNeeded * (1 + ResilienceWiring.StandardProfile.MaxRetryAttempts),
            $"unexpected extra attempts ({handler.Attempts}): only one retry layer may run");
        Assert.NotNull(last);

        // Open: the next call is rejected by the breaker without touching the wire.
        var attemptsWhenOpened = handler.Attempts;
        var rejected = await Assert.ThrowsAnyAsync<Exception>(() => chat.GetResponseAsync("hi"));

        Assert.Equal(attemptsWhenOpened, handler.Attempts);
        Assert.True(
            Unwrap(rejected).OfType<BrokenCircuitException>().Any(),
            $"expected a BrokenCircuitException, got {rejected.GetType().Name}: {rejected.Message}");
    }

    private static IEnumerable<Exception> Unwrap(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            yield return e;
        }
    }

    private static IChatClient BuildChatClient(ScriptedHandler handler)
    {
        var values = new Dictionary<string, string?>
        {
            ["SmartDocs:Llm:Provider"] = "AzureOpenAI",
            ["SmartDocs:Llm:Endpoint"] = "https://my-aoai.openai.azure.com/",
            ["SmartDocs:Llm:ApiKey"] = "test-key-only",
            ["SmartDocs:Llm:ChatModel"] = "gpt-test-deployment",
            ["SmartDocs:Llm:EmbeddingModel"] = "embedding-test-deployment",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSmartDocsCore(configuration);
        services.AddResilientLlmHttpClient(LlmTransportRegistration.ChatClientName);
        services.AddHttpClient(LlmTransportRegistration.ChatClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        return services.BuildServiceProvider().GetRequiredService<IChatClient>();
    }

    private static Func<HttpResponseMessage> Respond(HttpStatusCode status, string body, int? retryAfterSeconds = null) => () =>
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        }

        return response;
    };

    /// <summary>Replays the scripted responses in order; the last one repeats.</summary>
    private sealed class ScriptedHandler(params Func<HttpResponseMessage>[] script) : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _attempts);
            var step = script[Math.Min(n - 1, script.Length - 1)];
            return Task.FromResult(step());
        }
    }
}
