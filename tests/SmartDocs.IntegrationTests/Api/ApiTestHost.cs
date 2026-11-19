using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartDocs.Api;

namespace SmartDocs.IntegrationTests.Api;

/// <summary>
/// Boots SmartDocs.Api with a chosen environment and configuration, a deterministic
/// offline embedding generator, a call-counting chat client and, unless
/// <c>headerAuth</c> is false, a header-based test authentication scheme
/// (<see cref="HeaderAuthHandler"/>) as the default scheme. No external service is
/// contacted.
/// </summary>
internal sealed class ApiTestHost : WebApplicationFactory<Program>
{
    private readonly string _environment;
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly bool _headerAuth;

    public ApiTestHost(
        string environment = "Development",
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        bool headerAuth = true)
    {
        _environment = environment;
        _settings = settings ?? new Dictionary<string, string?>();
        _configureServices = configureServices;
        _headerAuth = headerAuth;
    }

    /// <summary>The chat client every chat call reaches (generation and LLM reranking).</summary>
    public CountingChatClient Chat { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment(_environment);
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IChatClient>(Chat);
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashingEmbeddingGenerator());
            if (_headerAuth)
            {
                services.AddAuthentication(HeaderAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, HeaderAuthHandler>(HeaderAuthHandler.SchemeName, _ => { });
            }
            _configureServices?.Invoke(services);
        });
    }
}

/// <summary>
/// Authenticates a request that carries <see cref="ClearanceHeader"/>, issuing a
/// principal with a <c>clearance</c> claim of that value, the subject
/// <c>user-{clearance}</c> and the tenant <see cref="TenantHeader"/> (default
/// <c>contoso-demo</c>, the OfflineDemo tenant). A request without the header stays
/// anonymous.
/// </summary>
internal sealed class HeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "TestHeader";
    public const string ClearanceHeader = "X-Test-Clearance";
    public const string TenantHeader = "X-Test-Tenant";
    public const string DefaultTenant = "contoso-demo";

    public HeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(ClearanceHeader, out var clearance) || string.IsNullOrWhiteSpace(clearance))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var tenant = Request.Headers.TryGetValue(TenantHeader, out var t) && !string.IsNullOrWhiteSpace(t)
            ? t.ToString()
            : DefaultTenant;
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, SubjectFor(clearance.ToString())),
            new Claim("clearance", clearance.ToString()),
            new Claim("tid", tenant),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }

    /// <summary>The subject the handler issues for <paramref name="clearance"/>.</summary>
    public static string SubjectFor(string clearance) => $"user-{clearance}";
}

/// <summary>A chat client that answers every request with one cited sentence and counts the calls.</summary>
internal sealed class CountingChatClient : IChatClient
{
    private int _calls;

    public const string AnswerText = "Parental leave is sixteen weeks [Source 1].";

    public int Calls => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, AnswerText)) { ModelId = "test-model" });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, AnswerText) { ModelId = "test-model" };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IChatClient) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Deterministic bag-of-words embeddings: each lower-cased word is hashed into one
/// of 64 buckets and the vector is L2-normalized. Texts that share words land close.
/// </summary>
internal sealed class HashingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int Dimensions = 64;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            result.Add(new Embedding<float>(Embed(value)));
        }
        return Task.FromResult(result);
    }

    private static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var word in text.Split([' ', '.', ',', ';', ':', '?', '!'], StringSplitOptions.RemoveEmptyEntries))
        {
            var bucket = (int)((uint)StableHash(word.ToUpperInvariant()) % Dimensions);
            vector[bucket] += 1f;
        }
        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm > 0)
        {
            for (int i = 0; i < vector.Length; i++)
            {
                vector[i] /= norm;
            }
        }
        else
        {
            vector[0] = 1f;
        }
        return vector;
    }

    private static int StableHash(string s)
    {
        unchecked
        {
            int h = (int)2166136261;
            foreach (var c in s)
            {
                h = (h ^ c) * 16777619;
            }
            return h;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
