namespace SmartDocs.Api.HealthChecks;

/// <summary>
/// The external dependencies the API composes or probes (Ch 25 §"Health checks"),
/// bound from the <c>SmartDocs</c> section with the same structured names
/// <c>deploy/modules/appService.bicep</c> writes as app settings
/// (<c>SmartDocs__Cache__Redis__Host</c> is <c>SmartDocs:Cache:Redis:Host</c>, and so on).
/// A blank value means "not configured in this environment". Whether a blank or
/// unreachable dependency fails readiness depends on the composed configuration:
/// see <see cref="SmartDocsHealthChecks"/>.
/// </summary>
public sealed class DependencyEndpointOptions
{
    /// <summary>Configuration section bound to this class.</summary>
    public const string SectionName = "SmartDocs";

    /// <summary><c>SmartDocs:Retrieval</c>: the vector-store backend and its endpoints.</summary>
    public RetrievalDependencyOptions Retrieval { get; set; } = new();

    /// <summary><c>SmartDocs:Cache</c>: the distributed cache.</summary>
    public CacheDependencyOptions Cache { get; set; } = new();

    /// <summary><c>SmartDocs:Graph</c>: the knowledge-graph store.</summary>
    public GraphDependencyOptions Graph { get; set; } = new();

    /// <summary><c>SmartDocs:Audit</c>: the compliance audit store.</summary>
    public AuditDependencyOptions Audit { get; set; } = new();

    /// <summary><c>SmartDocs:AppConfig</c>: Azure App Configuration.</summary>
    public AppConfigDependencyOptions AppConfig { get; set; } = new();

    /// <summary><c>SmartDocs:Storage</c>: blob storage for source documents.</summary>
    public StorageDependencyOptions Storage { get; set; } = new();
}

/// <summary><c>SmartDocs:Retrieval</c>. The same keys <c>RetrievalBackendRegistration</c> composes the store from.</summary>
public sealed class RetrievalDependencyOptions
{
    /// <summary><c>in-memory-demo</c>, <c>qdrant</c> or <c>azure-search</c>.</summary>
    public string? Backend { get; set; }

    /// <summary><c>SmartDocs:Retrieval:Qdrant</c>.</summary>
    public QdrantDependencyOptions Qdrant { get; set; } = new();

    /// <summary><c>SmartDocs:Retrieval:AzureSearch</c>.</summary>
    public AzureSearchDependencyOptions AzureSearch { get; set; } = new();
}

/// <summary><c>SmartDocs:Retrieval:Qdrant</c>.</summary>
public sealed class QdrantDependencyOptions
{
    /// <summary>Qdrant host name or IP (no scheme, no port), e.g. <c>localhost</c>.</summary>
    public string? Host { get; set; }

    /// <summary>The collection the API searches.</summary>
    public string? Collection { get; set; }

    /// <summary>The REST port the readiness probe hits <c>/healthz</c> on. Default 6333 (gRPC stays on 6334).</summary>
    public int HttpPort { get; set; } = 6333;

    /// <summary>Probe (and connect) over TLS. Default false.</summary>
    public bool Https { get; set; }
}

/// <summary><c>SmartDocs:Retrieval:AzureSearch</c>.</summary>
public sealed class AzureSearchDependencyOptions
{
    /// <summary>The service endpoint, e.g. <c>https://name.search.windows.net</c>.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The index the API searches.</summary>
    public string? IndexName { get; set; }
}

/// <summary><c>SmartDocs:Cache</c>.</summary>
public sealed class CacheDependencyOptions
{
    /// <summary><c>SmartDocs:Cache:Redis</c>.</summary>
    public RedisDependencyOptions Redis { get; set; } = new();
}

/// <summary><c>SmartDocs:Cache:Redis</c>.</summary>
public sealed class RedisDependencyOptions
{
    /// <summary>
    /// Redis <c>host:port</c>, e.g. <c>localhost:6379</c> or the Azure Cache for Redis
    /// <c>name.redis.cache.windows.net:6380</c>. When blank the API uses the in-memory
    /// distributed cache and the process-local conversation store.
    /// </summary>
    public string? Host { get; set; }

    /// <summary>Connect over TLS. When unset, TLS is used on port 6380 (the Azure TLS port) only.</summary>
    public bool? Ssl { get; set; }

    /// <summary>
    /// How the API signs in to Redis: blank or <see cref="RedisAuthentication.None"/> for an
    /// unauthenticated local Redis, <see cref="RedisAuthentication.EntraId"/> for Azure Cache
    /// for Redis with <c>aad-enabled</c> (deploy/modules/redis.bicep): a managed-identity
    /// token, refreshed by Microsoft.Azure.StackExchangeRedis, instead of an access key.
    /// </summary>
    public string? Authentication { get; set; }

    /// <summary>
    /// Client id of a user-assigned managed identity for <see cref="RedisAuthentication.EntraId"/>.
    /// Blank means the system-assigned identity of the site (the deploy default).
    /// </summary>
    public string? ManagedIdentityClientId { get; set; }
}

/// <summary>The values of <c>SmartDocs:Cache:Redis:Authentication</c>.</summary>
public static class RedisAuthentication
{
    /// <summary>No credential: a local Redis without auth.</summary>
    public const string None = "None";

    /// <summary>Entra ID sign-in with the site's managed identity (Azure Cache for Redis).</summary>
    public const string EntraId = "EntraId";
}

/// <summary><c>SmartDocs:Graph</c>.</summary>
public sealed class GraphDependencyOptions
{
    /// <summary><c>SmartDocs:Graph:Neo4j</c>.</summary>
    public Neo4jDependencyOptions Neo4j { get; set; } = new();
}

/// <summary><c>SmartDocs:Graph:Neo4j</c>.</summary>
public sealed class Neo4jDependencyOptions
{
    /// <summary>The Bolt URI, e.g. <c>bolt://localhost:7687</c>.</summary>
#pragma warning disable CA1056 // A Bolt URI is configuration text; System.Uri adds nothing to a bound setting.
    public string? Uri { get; set; }
#pragma warning restore CA1056

    /// <summary>The Neo4j password (a Key Vault reference in Azure).</summary>
    public string? Password { get; set; }
}

/// <summary><c>SmartDocs:Audit</c>.</summary>
public sealed class AuditDependencyOptions
{
    /// <summary><c>SmartDocs:Audit:Cosmos</c>.</summary>
    public CosmosDependencyOptions Cosmos { get; set; } = new();
}

/// <summary><c>SmartDocs:Audit:Cosmos</c>.</summary>
public sealed class CosmosDependencyOptions
{
    /// <summary>The Cosmos DB account endpoint.</summary>
    public string? Endpoint { get; set; }
}

/// <summary><c>SmartDocs:AppConfig</c>.</summary>
public sealed class AppConfigDependencyOptions
{
    /// <summary>The Azure App Configuration store endpoint.</summary>
    public string? Endpoint { get; set; }
}

/// <summary><c>SmartDocs:Storage</c>.</summary>
public sealed class StorageDependencyOptions
{
    /// <summary>The blob service endpoint.</summary>
    public string? BlobEndpoint { get; set; }
}
