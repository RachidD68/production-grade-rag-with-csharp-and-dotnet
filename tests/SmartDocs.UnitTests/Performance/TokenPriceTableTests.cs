using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Performance.Cost;

namespace SmartDocs.UnitTests.Performance;

public sealed class TokenPriceTableTests
{
    // Test figures only: chosen to make the arithmetic obvious, not real list prices.
    private static IConfiguration Config(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["SmartDocs:Pricing:Version"] = "test-2026-11-05",
            ["SmartDocs:Pricing:Deployments:chat-a:InputPerMillionTokens"] = "2",
            ["SmartDocs:Pricing:Deployments:chat-a:CachedInputPerMillionTokens"] = "0.5",
            ["SmartDocs:Pricing:Deployments:chat-a:OutputPerMillionTokens"] = "10",
            ["SmartDocs:Pricing:Deployments:chat-a:PriceDate"] = "2026-11-05",
            ["SmartDocs:Pricing:Deployments:chat-a:Source"] = "unit-test",
            ["SmartDocs:Pricing:Deployments:embed-a:EmbeddingPerMillionTokens"] = "0.1",
            ["SmartDocs:Pricing:Deployments:embed-a:PriceDate"] = "2026-11-05",
            ["SmartDocs:Pricing:Deployments:embed-a:Source"] = "unit-test",
        };
        foreach (var (key, value) in extra)
        {
            values[key] = value;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public void Binds_dated_per_deployment_prices_from_configuration()
    {
        var table = TokenPriceTable.FromConfiguration(Config());

        Assert.Equal("test-2026-11-05", table.Version);
        Assert.Equal(UnknownPriceBehavior.Throw, table.UnknownPriceBehavior);

        var chat = table.GetRequiredChatPricing("CHAT-A"); // deployment names are case-insensitive
        Assert.Equal(2e-6, chat.InputPerToken, precision: 12);
        Assert.Equal(0.5e-6, chat.CachedInputPerToken!.Value, precision: 12);
        Assert.Equal(10e-6, chat.OutputPerToken, precision: 12);
        Assert.Equal(new DateOnly(2026, 11, 5), chat.PriceDate);
        Assert.Equal("unit-test", chat.Source);
        Assert.Equal("CHAT-A", chat.Deployment);

        var embed = table.GetRequiredEmbeddingPricing("embed-a");
        Assert.Equal(0.1e-6, embed.EmbeddingPerToken, precision: 12);
    }

    [Fact]
    public void Missing_section_fails_fast()
    {
        var empty = new ConfigurationBuilder().Build();

        var ex = Assert.Throws<InvalidOperationException>(() => TokenPriceTable.FromConfiguration(empty));
        Assert.Contains("SmartDocs:Pricing", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Entry_without_date_or_source_is_rejected()
    {
        var config = Config(("SmartDocs:Pricing:Deployments:chat-b:InputPerMillionTokens", "1"),
                            ("SmartDocs:Pricing:Deployments:chat-b:OutputPerMillionTokens", "1"));

        var ex = Assert.Throws<InvalidOperationException>(() => TokenPriceTable.FromConfiguration(config));
        Assert.Contains("chat-b", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Negative_price_is_rejected()
    {
        var config = Config(("SmartDocs:Pricing:Deployments:chat-a:OutputPerMillionTokens", "-1"));

        Assert.Throws<InvalidOperationException>(() => TokenPriceTable.FromConfiguration(config));
    }

    [Fact]
    public void Unknown_deployment_has_no_price_and_the_required_lookup_names_it()
    {
        var table = TokenPriceTable.FromConfiguration(Config());

        Assert.False(table.TryGetChatPricing("gpt-unknown", out _));
        Assert.False(table.TryGetChatPricing("embed-a", out _)); // embedding-only entry has no chat price
        var ex = Assert.Throws<InvalidOperationException>(() => table.GetRequiredChatPricing("gpt-unknown"));
        Assert.Contains("gpt-unknown", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddTokenPricing_registers_the_validated_table()
    {
        var services = new ServiceCollection();
        services.AddTokenPricing(Config());

        using var provider = services.BuildServiceProvider();
        var table = provider.GetRequiredService<TokenPriceTable>();

        Assert.Contains("chat-a", table.Deployments);
    }

    [Fact]
    public void AddTokenPricing_without_a_section_fails_at_registration()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddTokenPricing(new ConfigurationBuilder().Build()));
    }

    [Fact]
    public void Chat_cost_bills_cached_input_at_the_cached_rate()
    {
        var pricing = TokenPricing.FromPerMillionTokens(
            inputPerMillion: 2, outputPerMillion: 10, cachedInputPerMillion: 0.5);

        // 1,000 input of which 600 cached, 100 output:
        // 400 * 2e-6 + 600 * 0.5e-6 + 100 * 10e-6 = 0.0008 + 0.0003 + 0.001 = 0.0021
        Assert.Equal(0.0021, pricing.ChatCost(1_000, 600, 100), precision: 12);
    }

    [Fact]
    public void Chat_cost_without_a_cached_rate_bills_cached_input_at_the_input_rate()
    {
        var pricing = TokenPricing.FromPerMillionTokens(inputPerMillion: 2, outputPerMillion: 10);

        Assert.Equal(0.002 + 0.001, pricing.ChatCost(1_000, 600, 100), precision: 12);
    }

    [Fact]
    public async Task Chat_decorator_prices_the_configured_deployment_including_cached_input()
    {
        var table = TokenPriceTable.FromConfiguration(Config());
        var inner = new UsageChatClient(input: 1_000, cached: 600, output: 100);
        var client = new CostTrackingChatClient(inner, "tpt-chat", table, "chat-a");

        var (usd, _) = await CaptureAsync("tpt-chat", () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")]));

        Assert.True(client.IsPriced);
        Assert.Equal(0.0021, usd, precision: 12);
    }

    [Fact]
    public void Chat_decorator_fails_fast_for_an_unpriced_deployment_by_default()
    {
        var table = TokenPriceTable.FromConfiguration(Config());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new CostTrackingChatClient(new UsageChatClient(1, 0, 1), "t", table, "gpt-unknown"));
        Assert.Contains("gpt-unknown", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_decorator_records_unknown_cost_when_the_table_allows_it()
    {
        var table = TokenPriceTable.FromConfiguration(
            Config(("SmartDocs:Pricing:UnknownPriceBehavior", "WarnAndRecordUnknown")));
        var client = new CostTrackingChatClient(
            new UsageChatClient(input: 300, cached: 0, output: 200), "tpt-unknown", table, "gpt-unknown");

        var (usd, unpriced) = await CaptureAsync("tpt-unknown", () => client.GetResponseAsync([new ChatMessage(ChatRole.User, "q")]));

        Assert.False(client.IsPriced);
        Assert.Equal(0, usd);          // no guessed dollar figure
        Assert.Equal(500, unpriced);   // the tokens are still visible, marked unknown
    }

    [Fact]
    public async Task Embedding_decorator_prices_the_configured_deployment()
    {
        var table = TokenPriceTable.FromConfiguration(Config());
        var generator = new CostTrackingEmbeddingGenerator(new UsageEmbeddingGenerator(10_000), "tpt-embed", table, "embed-a");

        var (usd, _) = await CaptureAsync("tpt-embed", () => generator.GenerateAsync(["a"]));

        Assert.Equal(0.001, usd, precision: 12); // 10,000 * 0.1e-6
    }

    [Fact]
    public void Embedding_decorator_fails_fast_for_a_chat_only_deployment()
    {
        var table = TokenPriceTable.FromConfiguration(Config());

        Assert.Throws<InvalidOperationException>(() =>
            new CostTrackingEmbeddingGenerator(new UsageEmbeddingGenerator(1), "t", table, "chat-a"));
    }

    private static async Task<(double Usd, long Unpriced)> CaptureAsync(string tenant, Func<Task> act)
    {
        double usd = 0;
        long unpriced = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == CostMeter.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };

        // The meter is process-global; scope to this test's tenant.
        static bool IsTenant(ReadOnlySpan<KeyValuePair<string, object?>> tags, string tenant)
        {
            foreach (var t in tags)
            {
                if (t.Key == CostMeter.TenantTag && (t.Value as string) == tenant)
                {
                    return true;
                }
            }
            return false;
        }

        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            if (IsTenant(tags, tenant))
            {
                usd += value;
            }
        });
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == CostMeter.UnpricedTokensInstrument && IsTenant(tags, tenant))
            {
                unpriced += value;
            }
        });
        listener.Start();
        await act();
        return (usd, unpriced);
    }

    private sealed class UsageChatClient(long input, long cached, long output) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = new UsageDetails
                {
                    InputTokenCount = input,
                    CachedInputTokenCount = cached,
                    OutputTokenCount = output,
                },
            });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class UsageEmbeddingGenerator(long input) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>((float[])[1f])).ToList())
            {
                Usage = new UsageDetails { InputTokenCount = input },
            });

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
