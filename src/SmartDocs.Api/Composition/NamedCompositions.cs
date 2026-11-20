using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Registry;
using SmartDocs.Security.Authorization;

namespace SmartDocs.Api.Composition;

/// <summary>
/// The three named ways SmartDocs.Api is put together (Ch29). The name is read from
/// <c>SmartDocs:Composition</c>; it fixes which environments, backends, providers,
/// registries, pointers and entitlement sources the host may run with, and startup
/// refuses any other combination.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SmartDocsComposition>))]
public enum SmartDocsComposition
{
    /// <summary>
    /// Development only, no key and no network: the offline clients, the seeded demo
    /// corpus in memory, in-memory registries, a fixed demo principal
    /// (tenant <c>contoso-demo</c>) and no authentication.
    /// </summary>
    OfflineDemo,

    /// <summary>
    /// A developer machine or a staging box: Ollama, Qdrant, the durable file registries
    /// the reindex job writes, a revocable entitlement file and JWT bearer authentication.
    /// </summary>
    LocalReference,

    /// <summary>
    /// Azure: Azure OpenAI, Azure AI Search (or Qdrant), the durable registries on the
    /// shared file mount, entitlements from the token, Redis and Entra ID JWTs.
    /// </summary>
    AzureReference,
}

/// <summary>What one <see cref="SmartDocsComposition"/> may run with.</summary>
/// <param name="Name">The composition.</param>
/// <param name="AllowedEnvironments">The host environments it may run in; empty means any.</param>
/// <param name="AllowedBackends">The vector backends (<c>SmartDocs:Retrieval:Backend</c>).</param>
/// <param name="AllowedProviders">The LLM providers (<c>SmartDocs:Llm:Provider</c>).</param>
/// <param name="MinimumRegistryDurability">The weakest document and generation registry it accepts.</param>
/// <param name="AllowedPointerKinds">The active-generation pointers (<c>SmartDocs:Generations:Pointer</c>).</param>
/// <param name="AllowedEntitlementSources">The entitlement sources (<c>SmartDocs:Authorization:EntitlementSource</c>).</param>
/// <param name="RequiresAuthentication">False only for OfflineDemo, whose principal is the fixed demo subject.</param>
/// <param name="RequiresDistributedCache">True when the host scales out (Redis).</param>
/// <param name="RequiresOwnershipIndex">True when the disclosure guard must check every row against the document registry.</param>
public sealed record CompositionProfile(
    SmartDocsComposition Name,
    IReadOnlySet<string> AllowedEnvironments,
    IReadOnlySet<string> AllowedBackends,
    IReadOnlySet<LlmProvider> AllowedProviders,
    RegistryDurability MinimumRegistryDurability,
    IReadOnlySet<string> AllowedPointerKinds,
    IReadOnlySet<string> AllowedEntitlementSources,
    bool RequiresAuthentication,
    bool RequiresDistributedCache,
    bool RequiresOwnershipIndex);

/// <summary>Reference: the three profiles, as the Ch29 table prints them.</summary>
public static class CompositionProfiles
{
    private static readonly CompositionProfile OfflineDemo = new(
        SmartDocsComposition.OfflineDemo,
        Set("Development"),
        Set(RetrievalBackends.InMemoryDemo),
        new HashSet<LlmProvider> { LlmProvider.Offline },
        RegistryDurability.Volatile,
        Set(PointerKinds.InMemory),
        Set(EntitlementSources.InMemory),
        RequiresAuthentication: false,
        RequiresDistributedCache: false,
        RequiresOwnershipIndex: false);

    private static readonly CompositionProfile LocalReference = new(
        SmartDocsComposition.LocalReference,
        Set("Development", "Staging"),
        Set(RetrievalBackends.Qdrant),
        new HashSet<LlmProvider> { LlmProvider.Ollama },
        RegistryDurability.Durable,
        Set(PointerKinds.File, PointerKinds.QdrantAlias, PointerKinds.PostgresRow),
        Set(EntitlementSources.File),
        RequiresAuthentication: true,
        RequiresDistributedCache: false,
        RequiresOwnershipIndex: true);

    private static readonly CompositionProfile AzureReference = new(
        SmartDocsComposition.AzureReference,
        Set(),
        Set(RetrievalBackends.AzureSearch, RetrievalBackends.Qdrant),
        new HashSet<LlmProvider> { LlmProvider.AzureOpenAI },
        RegistryDurability.Durable,
        Set(PointerKinds.AzureSearchAlias, PointerKinds.QdrantAlias, PointerKinds.PostgresRow),
        Set(EntitlementSources.Claims),
        RequiresAuthentication: true,
        RequiresDistributedCache: true,
        RequiresOwnershipIndex: true);

    /// <summary>The profile of <paramref name="composition"/>.</summary>
    /// <param name="composition">The composition.</param>
    public static CompositionProfile For(SmartDocsComposition composition) => composition switch
    {
        SmartDocsComposition.OfflineDemo => OfflineDemo,
        SmartDocsComposition.LocalReference => LocalReference,
        SmartDocsComposition.AzureReference => AzureReference,
        _ => throw new ArgumentOutOfRangeException(nameof(composition), composition, "Unknown composition."),
    };

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}

/// <summary>One startup check of a composition.</summary>
/// <param name="Name">What was checked (for example <c>backend</c> or <c>entitlement-source</c>).</param>
/// <param name="Passed">Whether the configuration satisfies it.</param>
/// <param name="Detail">The choice that passed, or what is missing and how to fix it.</param>
public sealed record CompositionCheck(string Name, bool Passed, string Detail);

/// <summary>Every startup check of one composition, and the revocation SLA it runs with.</summary>
/// <param name="Composition">The composition that was validated.</param>
/// <param name="Checks">Every check, passed or not, in order.</param>
/// <param name="RevocationSla">How long a revoked grant can still be served (Ch13).</param>
public sealed record CompositionReport(SmartDocsComposition Composition, IReadOnlyList<CompositionCheck> Checks, string RevocationSla)
{
    /// <summary>True when every check passed.</summary>
    public bool IsValid => Checks.All(c => c.Passed);
}

/// <summary>Thrown at startup when a composition's checks fail. The message lists every failed check.</summary>
/// <param name="report">The failing report.</param>
public sealed class CompositionValidationException(CompositionReport report)
    : InvalidOperationException(Describe(report))
{
    /// <summary>The failing report.</summary>
    public CompositionReport Report { get; } = report;

    private static string Describe(CompositionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var failed = report.Checks.Where(c => !c.Passed).Select(c => $"  - {c.Name}: {c.Detail}");
        return $"The {report.Composition} composition cannot start:{Environment.NewLine}{string.Join(Environment.NewLine, failed)}";
    }
}

/// <summary>
/// Checks a configuration against a <see cref="CompositionProfile"/>. Every check runs, so one
/// failed start names every missing or forbidden setting at once.
/// </summary>
public static class CompositionValidator
{
    /// <summary>Validate <paramref name="configuration"/> in <paramref name="environment"/> against <paramref name="profile"/>.</summary>
    /// <param name="profile">The composition's profile.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="environment">The host environment.</param>
    public static CompositionReport Validate(CompositionProfile profile, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var choices = CompositionChoices.Read(profile, configuration);
        var checks = new List<CompositionCheck>
        {
            Environment(profile, environment),
            Backend(profile, choices),
            BackendSettings(configuration, choices),
            Provider(profile, configuration, choices),
            Registry("document-registry", CompositionKeys.RegistryDirectory, profile, choices.RegistryDirectory),
            Registry("generation-registry", CompositionKeys.GenerationsDirectory, profile, choices.GenerationsDirectory),
            Pointer(profile, choices),
            EntitlementSource(profile, choices),
            EntitlementCacheTtl(choices),
            Authentication(profile, choices),
            DistributedCache(profile, configuration),
            OwnershipIndex(profile, choices),
        };
        return new CompositionReport(profile.Name, checks, RevocationSla(choices));
    }

    internal static string RevocationSla(CompositionChoices choices)
    {
        var ttl = Seconds(choices.EntitlementCacheTtl);
        return choices.EntitlementSource switch
        {
            EntitlementSources.InMemory => $"<= {ttl} (entitlement cache TTL)",
            EntitlementSources.File => $"<= {Seconds(FileEntitlementSource.DefaultReloadInterval)} file reload + {ttl} entitlement cache TTL",
            // The guard caches by subject, not by token: a new token with fewer claims takes
            // effect only once the cached entitlements expire.
            EntitlementSources.Claims => $"token lifetime + {ttl} entitlement cache TTL (claims entitlement source: no server-side revocation)",
            _ => "unknown (no entitlement source)",
        };
    }

    private static string Seconds(TimeSpan value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value.TotalSeconds:0.###} s");

    private static CompositionCheck Environment(CompositionProfile profile, IHostEnvironment environment) =>
        profile.AllowedEnvironments.Count == 0 || profile.AllowedEnvironments.Contains(environment.EnvironmentName)
            ? new("environment", true, $"'{environment.EnvironmentName}' is allowed.")
            : new("environment", false,
                $"{profile.Name} is refused in the '{environment.EnvironmentName}' environment; it runs in {List(profile.AllowedEnvironments)} only.");

    private static CompositionCheck Backend(CompositionProfile profile, CompositionChoices choices) => choices.Backend switch
    {
        null => new("backend", false, $"{RetrievalBackendRegistration.BackendKey} is required: one of {List(profile.AllowedBackends)}."),
        var b when profile.AllowedBackends.Contains(b) => new("backend", true, $"{RetrievalBackendRegistration.BackendKey} = '{b}'."),
        var b => new("backend", false,
            $"{RetrievalBackendRegistration.BackendKey} = '{b}' is not allowed by {profile.Name}; expected one of {List(profile.AllowedBackends)}."),
    };

    private static CompositionCheck BackendSettings(IConfiguration configuration, CompositionChoices choices)
    {
        if (choices.Backend is null)
        {
            return new("backend-settings", false, "No backend is selected.");
        }
        var problems = RetrievalBackendRegistration.SettingProblems(configuration, choices.Backend);
        return problems.Count == 0
            ? new("backend-settings", true, $"Every setting '{choices.Backend}' needs is present.")
            : new("backend-settings", false, string.Join(" ", problems));
    }

    private static CompositionCheck Provider(CompositionProfile profile, IConfiguration configuration, CompositionChoices choices)
    {
        var key = $"{LlmClientOptions.SectionName}:{nameof(LlmClientOptions.Provider)}";
        if (choices.Provider is not { } provider)
        {
            return new("llm-provider", false, $"{key} = '{configuration[key]}' is not a known provider.");
        }
        return profile.AllowedProviders.Contains(provider)
            ? new("llm-provider", true, $"{key} = '{provider}'.")
            : new("llm-provider", false,
                $"{key} = '{provider}' is not allowed by {profile.Name}; expected {List(profile.AllowedProviders.Select(p => p.ToString()))}.");
    }

    private static CompositionCheck Registry(string name, string key, CompositionProfile profile, string? directory)
    {
        if (profile.MinimumRegistryDurability == RegistryDurability.Volatile)
        {
            return new(name, true, "In memory (Volatile): reseeded on every start.");
        }
        return string.IsNullOrWhiteSpace(directory)
            ? new(name, false, $"{key} is required: {profile.Name} needs a Durable registry (the folder the reindex job writes).")
            : new(name, true, $"Durable, read lock-free from '{directory}'.");
    }

    private static CompositionCheck Pointer(CompositionProfile profile, CompositionChoices choices)
    {
        var kind = choices.PointerKind;
        if (kind is null || !profile.AllowedPointerKinds.Contains(kind))
        {
            return new("generation-pointer", false,
                $"{CompositionKeys.Pointer} = '{kind}' is not allowed by {profile.Name}; expected one of {List(profile.AllowedPointerKinds)}.");
        }
        var problem = kind switch
        {
            PointerKinds.File when string.IsNullOrWhiteSpace(choices.GenerationsDirectory) =>
                $"the file pointer lives in {CompositionKeys.GenerationsDirectory}, which is not set.",
            PointerKinds.QdrantAlias when choices.Backend != RetrievalBackends.Qdrant =>
                $"a Qdrant alias needs {RetrievalBackendRegistration.BackendKey} = '{RetrievalBackends.Qdrant}'.",
            PointerKinds.AzureSearchAlias when choices.Backend != RetrievalBackends.AzureSearch =>
                $"an Azure AI Search alias needs {RetrievalBackendRegistration.BackendKey} = '{RetrievalBackends.AzureSearch}'.",
            PointerKinds.PostgresRow when string.IsNullOrWhiteSpace(choices.PostgresConnectionString) =>
                $"{CompositionKeys.PostgresConnectionString} is required by the postgres-row pointer.",
            _ => null,
        };
        return problem is null
            ? new("generation-pointer", true, $"'{kind}' over the alias '{choices.Alias}'.")
            : new("generation-pointer", false, $"{CompositionKeys.Pointer} = '{kind}': {problem}");
    }

    private static CompositionCheck EntitlementSource(CompositionProfile profile, CompositionChoices choices)
    {
        var source = choices.EntitlementSource;
        if (source is null || !profile.AllowedEntitlementSources.Contains(source))
        {
            return new("entitlement-source", false,
                $"{CompositionKeys.EntitlementSource} = '{source}' is not allowed by {profile.Name}; expected {List(profile.AllowedEntitlementSources)}.");
        }
        if (source == EntitlementSources.File)
        {
            if (string.IsNullOrWhiteSpace(choices.EntitlementsFile))
            {
                return new("entitlement-source", false, $"{CompositionKeys.EntitlementsFile} is required by the file entitlement source.");
            }
            if (!File.Exists(choices.EntitlementsFile))
            {
                return new("entitlement-source", false, $"{CompositionKeys.EntitlementsFile} = '{choices.EntitlementsFile}' does not exist.");
            }
        }
        return new("entitlement-source", true, $"'{source}'.");
    }

    private static CompositionCheck EntitlementCacheTtl(CompositionChoices choices) =>
        choices.EntitlementCacheTtl < TimeSpan.Zero
            ? new("entitlement-cache-ttl", false, $"{CompositionKeys.EntitlementCacheTtl} is not a non-negative TimeSpan.")
            : new("entitlement-cache-ttl", true, $"{Seconds(choices.EntitlementCacheTtl)}.");

    private static CompositionCheck Authentication(CompositionProfile profile, CompositionChoices choices)
    {
        if (!profile.RequiresAuthentication)
        {
            return new("authentication", true, "None: every request runs as the fixed demo subject.");
        }
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(choices.Audience))
        {
            missing.Add($"{CompositionKeys.Audience} is required.");
        }
        // A symmetric key is accepted by LocalReference only. That it also runs in Staging is by
        // design: LocalReference is refused in Production, so the key never reaches it.
        var hasKey = !string.IsNullOrWhiteSpace(choices.SigningKey);
        if (hasKey && profile.Name != SmartDocsComposition.LocalReference)
        {
            missing.Add($"{CompositionKeys.SigningKey} is accepted by LocalReference only; {profile.Name} validates tokens against {CompositionKeys.Authority}.");
        }
        else if (string.IsNullOrWhiteSpace(choices.Authority) && !hasKey)
        {
            missing.Add($"{CompositionKeys.Authority} is required (LocalReference may use {CompositionKeys.SigningKey} instead).");
        }
        else if (hasKey)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(choices.SigningKey!) < 32)
            {
                missing.Add($"{CompositionKeys.SigningKey} must be at least 32 bytes (HS256).");
            }
            if (string.IsNullOrWhiteSpace(choices.Issuer))
            {
                // Without it issuer validation is off: any holder of the key could mint tokens for any issuer.
                missing.Add($"{CompositionKeys.Issuer} is required with {CompositionKeys.SigningKey}, so the issuer is validated.");
            }
        }
        return missing.Count == 0
            ? new("authentication", true, $"{JwtBearerDefaults.AuthenticationScheme} ({(hasKey ? "symmetric signing key" : choices.Authority)}).")
            : new("authentication", false, string.Join(" ", missing));
    }

    private static CompositionCheck DistributedCache(CompositionProfile profile, IConfiguration configuration)
    {
        var key = DistributedCacheRegistration.RedisSectionName + ":Host";
        var host = configuration[key];
        if (!profile.RequiresDistributedCache)
        {
            return new("distributed-cache", true, string.IsNullOrWhiteSpace(host) ? "In process." : $"Redis at '{host}'.");
        }
        return string.IsNullOrWhiteSpace(host)
            ? new("distributed-cache", false, $"{key} is required: {profile.Name} scales out, so caches and conversations live in Redis.")
            : new("distributed-cache", true, $"Redis at '{host}'.");
    }

    private static CompositionCheck OwnershipIndex(CompositionProfile profile, CompositionChoices choices)
    {
        if (!profile.RequiresOwnershipIndex)
        {
            return new("ownership-index", true, "Checked against the in-memory registry when present; not required offline.");
        }
        return string.IsNullOrWhiteSpace(choices.RegistryDirectory)
            ? new("ownership-index", false, $"The disclosure guard checks every row's owner in the document registry; set {CompositionKeys.RegistryDirectory}.")
            : new("ownership-index", true, "Every disclosed row is checked against the document registry (TenantGuard).");
    }

    private static string List(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

/// <summary>
/// Composes SmartDocs.Api as one of the <see cref="SmartDocsComposition"/> profiles, and
/// maps the endpoint that reports how it was composed.
/// </summary>
public static class NamedCompositionExtensions
{
    /// <summary>The configuration key that names the composition.</summary>
    public const string CompositionKey = CompositionKeys.Composition;

    /// <summary>
    /// Read <c>SmartDocs:Composition</c> (required outside Development; Development defaults
    /// to <see cref="SmartDocsComposition.OfflineDemo"/>), validate the configuration against
    /// the profile, and throw <see cref="CompositionValidationException"/> listing every
    /// failed check. Then register the report and compose the host: the document and
    /// generation registries, the active-generation pointer, the entitlement source, the
    /// <see cref="DisclosureGuard"/> (with <see cref="SmartDocs.Security.Retrieval.TenantGuard"/>),
    /// the authorized reader path, the <see cref="SmartDocs.Core.Authorization.IRetrievalScopeFactory"/> that
    /// <see cref="RetrievalScopeMiddleware"/> calls, the retrieval chain and the pipeline
    /// (<see cref="ApiCompositionExtensions.AddSmartDocsApiRetrieval"/>,
    /// <see cref="ApiCompositionExtensions.AddSmartDocsApiPipeline"/>), and JWT bearer
    /// authentication when the profile requires it.
    /// </summary>
    /// <param name="builder">The web application builder.</param>
    /// <returns>The composition that was registered.</returns>
    /// <exception cref="InvalidOperationException">The composition is missing outside Development, or unknown.</exception>
    /// <exception cref="CompositionValidationException">A check of the profile failed.</exception>
    public static SmartDocsComposition AddSmartDocsComposition(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var composition = ReadComposition(builder.Configuration, builder.Environment);
        var profile = CompositionProfiles.For(composition);
        var report = CompositionValidator.Validate(profile, builder.Configuration, builder.Environment);
        if (!report.IsValid)
        {
            throw new CompositionValidationException(report);
        }

        CompositionRegistration.Register(builder.Services, builder.Configuration, builder.Environment, profile, report);
        return composition;
    }

    /// <summary>
    /// Run the service checks of the composition now (the reader store is the authorized
    /// one; every retriever was built or wrapped by it), then map <c>GET /health/composition</c>:
    /// the composition, every check (configuration and services) with its detail, and the
    /// revocation SLA. It never shows a secret value.
    /// </summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <exception cref="CompositionValidationException">A service check failed.</exception>
    public static IEndpointRouteBuilder MapCompositionReport(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        CompositionStartupCheck.Verify(app.ServiceProvider, app.ServiceProvider.GetRequiredService<CompositionReportHolder>());
        app.MapGet("/health/composition", (CompositionReport report) => Results.Ok(report))
            .WithName("CompositionReport")
            .WithTags("diagnostics");
        return app;
    }

    /// <summary>
    /// Run the endpoint inside the request's retrieval scope (<see cref="RetrievalScopeMiddleware"/>).
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint convention builder.</typeparam>
    /// <param name="builder">The endpoint.</param>
    public static TBuilder RequireRetrievalScope<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(RetrievalScopeMetadata.Instance);
        return builder;
    }

    private static SmartDocsComposition ReadComposition(ConfigurationManager configuration, IHostEnvironment environment)
    {
        var raw = configuration[CompositionKey]?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            if (!environment.IsDevelopment())
            {
                throw new InvalidOperationException(
                    $"{CompositionKey} is required in the '{environment.EnvironmentName}' environment: " +
                    $"set it to {nameof(SmartDocsComposition.LocalReference)} or {nameof(SmartDocsComposition.AzureReference)} " +
                    $"({nameof(SmartDocsComposition.OfflineDemo)} runs in Development only).");
            }
            return SmartDocsComposition.OfflineDemo;
        }
        return Enum.TryParse<SmartDocsComposition>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidOperationException(
                $"{CompositionKey} = '{raw}' is not a composition. Expected one of: {string.Join(", ", Enum.GetNames<SmartDocsComposition>())}.");
    }
}
