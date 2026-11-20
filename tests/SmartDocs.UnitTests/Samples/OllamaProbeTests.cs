using System.Net;
using System.Text;
using RagInDotNet.Samples.ContextualRetrievalDemo;

namespace SmartDocs.UnitTests.Samples;

/// <summary>
/// The configured-mode probe of the contextual-retrieval ladder: before the run it
/// asks Ollama for its installed models (<c>GET /api/tags</c>), so a missing
/// <c>OLLAMA_CHAT_MODEL</c> is a clean exit 2 instead of a failure mid-run.
/// </summary>
public sealed class OllamaProbeTests
{
    private static readonly Uri Endpoint = new("http://localhost:11434");

    private const string Tags =
        """{"models":[{"name":"llama3.2:latest","model":"llama3.2:latest"},{"name":"qwen3:8b","model":"qwen3:8b"}]}""";

    [Theory]
    [InlineData("llama3.2")]
    [InlineData("llama3.2:latest")]
    [InlineData("qwen3:8b")]
    public async Task An_installed_model_passes_the_probe(string model)
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, Tags));

        var probe = await OllamaProbe.CheckAsync(http, Endpoint, model);

        Assert.Null(probe.Refusal);
        Assert.Equal(0, probe.ExitCode);
    }

    [Theory]
    [InlineData("mistral")]
    [InlineData("qwen3")]
    [InlineData("llama3.2:1b")]
    public async Task A_model_missing_from_the_server_exits_2_and_names_the_model(string model)
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, Tags));

        var probe = await OllamaProbe.CheckAsync(http, Endpoint, model);

        Assert.Equal(2, probe.ExitCode);
        Assert.Contains($"'{model}'", probe.Refusal, StringComparison.Ordinal);
        Assert.Contains("ollama pull", probe.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_probe_asks_the_tags_endpoint()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Tags);
        using var http = new HttpClient(handler);

        await OllamaProbe.CheckAsync(http, new Uri("http://ollama.test:11434/"), "llama3.2");

        Assert.Equal(new Uri("http://ollama.test:11434/api/tags"), handler.LastRequest);
    }

    [Fact]
    public async Task An_unreachable_server_exits_2()
    {
        using var http = new HttpClient(new StubHandler(new HttpRequestException("connection refused")));

        var probe = await OllamaProbe.CheckAsync(http, Endpoint, "llama3.2");

        Assert.Equal(2, probe.ExitCode);
        Assert.Contains("not reachable", probe.Refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, Tags)]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{"other":1}""")]
    public async Task A_server_that_does_not_list_its_models_exits_2(HttpStatusCode status, string body)
    {
        using var http = new HttpClient(new StubHandler(status, body));

        var probe = await OllamaProbe.CheckAsync(http, Endpoint, "llama3.2");

        Assert.Equal(2, probe.ExitCode);
        Assert.NotNull(probe.Refusal);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body = string.Empty;
        private readonly Exception? _failure;

        public StubHandler(HttpStatusCode status, string body) => (_status, _body) = (status, body);

        public StubHandler(Exception failure) => _failure = failure;

        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri;
            if (_failure is not null)
            {
                throw _failure;
            }
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") });
        }
    }
}
