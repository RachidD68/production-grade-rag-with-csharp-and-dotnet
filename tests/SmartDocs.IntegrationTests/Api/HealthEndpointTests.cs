using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using SmartDocs.Api;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// In-memory smoke test that boots SmartDocs.Api end-to-end via
/// <see cref="WebApplicationFactory{TEntryPoint}"/>, with no test double at all, and
/// asserts the AddSmartDocsCore() wiring produced sane DI. Development runs the
/// OfflineDemo composition, so the appsettings.json defaults are the offline clients and
/// nothing outside the process is contacted.
/// </summary>
public sealed class HealthEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HealthEndpointTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Health_endpoint_reports_active_provider_and_models()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync(new Uri("/health", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();
        Assert.NotNull(body);
        Assert.Equal("ok", body.Status);

        // appsettings.json defaults — verify the binding made it through.
        Assert.Equal("Offline", body.Provider);
        Assert.Equal("offline-extractive", body.ChatModel);
        Assert.Equal("bag-of-words-256", body.EmbeddingModel);
        Assert.Equal("cl100k_base", body.TokenCounterEncoding);

        // Sanity: the registered clients are the Core offline ones (the chat client is the
        // extractive one made streamable).
        Assert.Contains("OfflineChatClient", body.ChatClientType, StringComparison.Ordinal);
        Assert.Contains("HashingEmbeddingGenerator", body.EmbeddingGeneratorType, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfflineDemo_answers_with_no_test_double_and_no_network()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            new Uri("/api/ask", UriKind.Relative),
            new AskRequest("How many weeks of parental leave do new parents get?"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("16 weeks", body.RootElement.GetProperty("answer").GetString(), StringComparison.Ordinal);
        var citation = Assert.Single(body.RootElement.GetProperty("citations").EnumerateArray());
        Assert.Equal("hr-parental", citation.GetProperty("documentId").GetString());
    }

    [Fact]
    public async Task OfflineDemo_streams_with_no_test_double_and_no_network()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            new Uri("/api/ask/stream", UriKind.Relative),
            new AskRequest("How many weeks of parental leave do new parents get?"));
        var text = await response.Content.ReadAsStringAsync();

        var events = text.Split('\n')
            .Where(l => l.StartsWith("event:", StringComparison.Ordinal))
            .Select(l => l["event:".Length..].Trim())
            .Distinct()
            .ToList();
        Assert.Equal(["sources", "token", "citations", "done"], events);
        Assert.Contains("16 weeks", text, StringComparison.Ordinal);
    }
}
