using System.Globalization;
using SmartDocs.Core.Configuration;

namespace SmartDocs.Api.Composition;

/// <summary>The configuration keys a named composition reads.</summary>
internal static class CompositionKeys
{
    public const string Composition = "SmartDocs:Composition";
    public const string RegistryDirectory = "SmartDocs:Registry:Directory";
    public const string GenerationsDirectory = "SmartDocs:Generations:Directory";
    public const string Pointer = "SmartDocs:Generations:Pointer";
    public const string Alias = "SmartDocs:Generations:Alias";
    public const string PostgresConnectionString = "SmartDocs:Generations:Postgres:ConnectionString";
    public const string EntitlementSource = "SmartDocs:Authorization:EntitlementSource";
    public const string EntitlementsFile = "SmartDocs:Authorization:EntitlementsFile";
    public const string EntitlementCacheTtl = "SmartDocs:Authorization:EntitlementCacheTtl";
    public const string Authority = "SmartDocs:Authentication:Authority";
    public const string Audience = "SmartDocs:Authentication:Audience";
    public const string Issuer = "SmartDocs:Authentication:Issuer";
    public const string SigningKey = "SmartDocs:Authentication:SigningKey";
}

/// <summary>The values of <c>SmartDocs:Generations:Pointer</c> (each pointer's <c>Kind</c>).</summary>
internal static class PointerKinds
{
    public const string InMemory = "in-memory";
    public const string File = "file";
    public const string QdrantAlias = "qdrant-alias";
    public const string AzureSearchAlias = "azure-search-alias";
    public const string PostgresRow = "postgres-row";
}

/// <summary>The values of <c>SmartDocs:Authorization:EntitlementSource</c> (Ch13 §5.1 table).</summary>
internal static class EntitlementSources
{
    public const string InMemory = "in-memory";
    public const string File = "file";
    public const string Claims = "claims";
}

/// <summary>
/// What a composition's configuration selects, with each profile's defaults applied: a
/// setting the profile allows only one value for may be left out.
/// </summary>
internal sealed record CompositionChoices(
    string? Backend,
    LlmProvider? Provider,
    string? RegistryDirectory,
    string? GenerationsDirectory,
    string? PointerKind,
    string Alias,
    string? PostgresConnectionString,
    string? EntitlementSource,
    string? EntitlementsFile,
    TimeSpan EntitlementCacheTtl,
    string? Authority,
    string? Audience,
    string? Issuer,
    string? SigningKey)
{
    /// <summary>The default revocation SLA (Q13): the disclosure guard's entitlement cache TTL.</summary>
    public static readonly TimeSpan DefaultEntitlementCacheTtl = TimeSpan.FromSeconds(30);

    public static CompositionChoices Read(CompositionProfile profile, IConfiguration configuration)
    {
        var backend = Value(configuration, RetrievalBackendRegistration.BackendKey)
            ?? (profile.AllowedBackends.Count == 1 ? profile.AllowedBackends.Single() : null);

        var providerKey = $"{LlmClientOptions.SectionName}:{nameof(LlmClientOptions.Provider)}";
        LlmProvider? provider = Value(configuration, providerKey) is { } raw
            ? Enum.TryParse<LlmProvider>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null
            : new LlmClientOptions().Provider;

        var pointer = Value(configuration, CompositionKeys.Pointer) ?? DefaultPointer(profile, backend);
        var alias = Value(configuration, CompositionKeys.Alias) ?? backend switch
        {
            RetrievalBackends.Qdrant => Value(configuration, $"{RetrievalBackendRegistration.SectionName}:Qdrant:Collection"),
            RetrievalBackends.AzureSearch => Value(configuration, $"{RetrievalBackendRegistration.SectionName}:AzureSearch:IndexName"),
            _ => null,
        } ?? RetrievalBackendRegistration.DemoCollectionName;

        var ttl = DefaultEntitlementCacheTtl;
        if (Value(configuration, CompositionKeys.EntitlementCacheTtl) is { } rawTtl)
        {
            ttl = TimeSpan.TryParse(rawTtl, CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.MinValue;
        }

        return new CompositionChoices(
            backend,
            provider,
            Value(configuration, CompositionKeys.RegistryDirectory),
            Value(configuration, CompositionKeys.GenerationsDirectory),
            pointer,
            alias,
            Value(configuration, CompositionKeys.PostgresConnectionString),
            Value(configuration, CompositionKeys.EntitlementSource)
                ?? (profile.AllowedEntitlementSources.Count == 1 ? profile.AllowedEntitlementSources.Single() : null),
            Value(configuration, CompositionKeys.EntitlementsFile),
            ttl,
            Value(configuration, CompositionKeys.Authority),
            Value(configuration, CompositionKeys.Audience),
            Value(configuration, CompositionKeys.Issuer),
            Value(configuration, CompositionKeys.SigningKey));
    }

    private static string? DefaultPointer(CompositionProfile profile, string? backend) => profile.Name switch
    {
        SmartDocsComposition.OfflineDemo => PointerKinds.InMemory,
        SmartDocsComposition.LocalReference => PointerKinds.File,
        _ => backend switch
        {
            RetrievalBackends.AzureSearch => PointerKinds.AzureSearchAlias,
            RetrievalBackends.Qdrant => PointerKinds.QdrantAlias,
            _ => null,
        },
    };

    private static string? Value(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
