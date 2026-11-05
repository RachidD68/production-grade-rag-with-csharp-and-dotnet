using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.DependencyInjection;
using SmartDocs.Performance;
using CoreDi = SmartDocs.Core.DependencyInjection.ServiceCollectionExtensions;

namespace SmartDocs.UnitTests.Configuration;

/// <summary>
/// The provider clients built by <c>AddSmartDocsCore</c> must actually use the
/// resilient named HttpClient when one is registered (first-edition defect: the
/// resilient clients were registered but the SDK clients built their own transport),
/// call the Azure OpenAI v1 endpoint, and keep exactly one retry layer.
/// </summary>
public sealed class ProviderTransportTests
{
    private const string ChatCompletionJson = """
        {"id":"chatcmpl-1","object":"chat.completion","created":1730000000,"model":"gpt-test",
         "choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}
        """;

    [Theory]
    [InlineData("https://my-aoai.openai.azure.com", "https://my-aoai.openai.azure.com/openai/v1/")]
    [InlineData("https://my-aoai.openai.azure.com/", "https://my-aoai.openai.azure.com/openai/v1/")]
    [InlineData("https://my-aoai.openai.azure.com/openai/v1", "https://my-aoai.openai.azure.com/openai/v1/")]
    [InlineData("https://my-aoai.openai.azure.com/openai/v1/", "https://my-aoai.openai.azure.com/openai/v1/")]
    public void Azure_endpoint_maps_to_the_v1_base_address(string endpoint, string expected)
    {
        Assert.Equal(new Uri(expected), CoreDi.ToV1Endpoint(endpoint));
    }

    [Fact]
    public async Task Azure_chat_goes_through_the_registered_named_client_on_the_v1_endpoint()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, ChatCompletionJson);
        var services = AzureServices(apiKey: "test-key-only");
        services.AddSingleton(new LlmTransportRegistration(LlmTransportRegistration.ChatClientName));
        services.AddHttpClient(LlmTransportRegistration.ChatClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        var chat = services.BuildServiceProvider().GetRequiredService<IChatClient>();
        var response = await chat.GetResponseAsync("hi");

        Assert.Equal("hello", response.Text);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://my-aoai.openai.azure.com/openai/v1/chat/completions", request.Uri.ToString());
        Assert.Contains("test-key-only", request.Authorization, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_resilient_transport_the_SDK_does_not_retry_on_its_own()
    {
        // The named client here has no resilience handler, so every attempt reaches the
        // stub: one attempt proves the SDK's own retry policy is off. (Without the
        // registration, the OpenAI SDK would retry a 503 three more times.)
        var handler = new RecordingHandler(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"busy"}}""");
        var services = AzureServices(apiKey: "test-key-only");
        services.AddSingleton(new LlmTransportRegistration(LlmTransportRegistration.ChatClientName));
        services.AddHttpClient(LlmTransportRegistration.ChatClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        var chat = services.BuildServiceProvider().GetRequiredService<IChatClient>();

        await Assert.ThrowsAsync<ClientResultException>(() => chat.GetResponseAsync("hi"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Entra_id_mode_sends_a_bearer_token_for_the_ai_azure_com_scope()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, ChatCompletionJson);
        var tokens = new FakeTokenProvider();
        var services = AzureServices(apiKey: null, useEntraId: true);
        services.AddSingleton<AuthenticationTokenProvider>(tokens);
        services.AddSingleton(new LlmTransportRegistration(LlmTransportRegistration.ChatClientName));
        services.AddHttpClient(LlmTransportRegistration.ChatClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        var chat = services.BuildServiceProvider().GetRequiredService<IChatClient>();
        await chat.GetResponseAsync("hi");

        Assert.Equal("Bearer fake-token", Assert.Single(handler.Requests).Authorization);
        Assert.Contains(CoreDi.AzureOpenAITokenScope, tokens.RequestedScopes);
    }

    [Fact]
    public void Entra_id_mode_without_a_token_provider_fails_with_a_clear_message()
    {
        var services = AzureServices(apiKey: null, useEntraId: true);

        var ex = Assert.Throws<InvalidOperationException>(
            () => services.BuildServiceProvider().GetRequiredService<IChatClient>());

        Assert.Contains("AuthenticationTokenProvider", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddResilientLlmHttpClient_registers_one_transport_marker_per_client_name()
    {
        var services = new ServiceCollection();
        services.AddResilientLlmHttpClient("llm");
        services.AddResilientLlmHttpClient("embeddings");
        services.AddResilientLlmHttpClient("llm");

        var names = services.BuildServiceProvider()
            .GetServices<LlmTransportRegistration>()
            .Select(r => r.ClientName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["embeddings", "llm"], names);
    }

    private static ServiceCollection AzureServices(string? apiKey, bool useEntraId = false)
    {
        var values = new Dictionary<string, string?>
        {
            ["SmartDocs:Llm:Provider"] = "AzureOpenAI",
            ["SmartDocs:Llm:Endpoint"] = "https://my-aoai.openai.azure.com/",
            ["SmartDocs:Llm:ApiKey"] = apiKey,
            ["SmartDocs:Llm:UseEntraId"] = useEntraId ? "true" : "false",
            ["SmartDocs:Llm:ChatModel"] = "gpt-test-deployment",
            ["SmartDocs:Llm:EmbeddingModel"] = "embedding-test-deployment",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSmartDocsCore(configuration);
        return services;
    }

    private sealed record RecordedRequest(Uri Uri, string Authorization);

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var auth = request.Headers.Authorization?.ToString()
                ?? (request.Headers.TryGetValues("api-key", out var keys) ? string.Join(",", keys) : string.Empty);
            Requests.Add(new RecordedRequest(request.RequestUri!, auth));
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FakeTokenProvider : AuthenticationTokenProvider
    {
        public List<string> RequestedScopes { get; } = [];

        public override GetTokenOptions? CreateTokenOptions(IReadOnlyDictionary<string, object> properties) =>
            new(properties);

        public override AuthenticationToken GetToken(GetTokenOptions options, CancellationToken cancellationToken)
        {
            Record(options);
            return new AuthenticationToken("fake-token", "Bearer", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AuthenticationToken> GetTokenAsync(GetTokenOptions options, CancellationToken cancellationToken)
        {
            Record(options);
            return ValueTask.FromResult(new AuthenticationToken("fake-token", "Bearer", DateTimeOffset.UtcNow.AddHours(1)));
        }

        private void Record(GetTokenOptions options)
        {
            if (options.Properties.TryGetValue(GetTokenOptions.ScopesPropertyName, out var value))
            {
                switch (value)
                {
                    case string scope:
                        RequestedScopes.Add(scope);
                        break;
                    case IEnumerable<string> scopes:
                        RequestedScopes.AddRange(scopes);
                        break;
                    case ReadOnlyMemory<string> memory:
                        RequestedScopes.AddRange(memory.ToArray());
                        break;
                    default:
                        RequestedScopes.Add(value?.ToString() ?? string.Empty);
                        break;
                }
            }
        }
    }
}
