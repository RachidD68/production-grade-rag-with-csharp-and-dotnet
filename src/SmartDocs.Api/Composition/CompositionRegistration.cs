using System.Collections.Immutable;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Qdrant.Client;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Registry;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Ingestion.Registry;
using SmartDocs.Retrieval.DependencyInjection;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Security;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;

namespace SmartDocs.Api.Composition;

/// <summary>The registrations behind <see cref="NamedCompositionExtensions.AddSmartDocsComposition"/>.</summary>
internal static class CompositionRegistration
{
    public static void Register(
        IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        CompositionProfile profile,
        CompositionReport report)
    {
        var choices = CompositionChoices.Read(profile, configuration);
        var holder = new CompositionReportHolder(report);
        services.AddSingleton(profile);
        services.AddSingleton(holder);
        services.AddTransient(sp => sp.GetRequiredService<CompositionReportHolder>().Report);
        services.AddTransient<IStartupFilter, CompositionStartupCheck>();

        services.AddHttpContextAccessor();
        services.TryAddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.TryAddSingleton<ISecurityAlertSink, LoggingSecurityAlertSink>();

        AddEntitlements(services, choices);
        AddRegistries(services, profile, choices);
        services.AddSmartDocsRetrievalBackend(configuration, environment);
        AddPointer(services, profile, choices);

        // One audited disclosure rule. Its entitlement cache TTL is the revocation SLA.
        services.AddSmartDocsDisclosureGuard(new DisclosureGuardOptions
        {
            EntitlementCacheTtl = choices.EntitlementCacheTtl,
            RequireOwnershipIndex = profile.RequiresOwnershipIndex,
        });

        // The reader IVectorStore: AuthorizedVectorStore -> GenerationRoutingVectorStore ->
        // the physical index the request was pinned to. Never the alias.
        services.AddSmartDocsAuthorizedRetrieval(new AuthorizedRetrievalOptions { LogicalName = choices.Alias });

        services.AddSingleton<IRetrievalScopeFactory>(sp => profile.RequiresAuthentication
            ? new ClaimsRetrievalScopeFactory(
                sp.GetRequiredService<IEntitlementSource>(),
                sp.GetRequiredService<IActiveGenerationPointer>(),
                new ClaimsRetrievalContextOptions())
            : new DemoRetrievalScopeFactory(
                sp.GetRequiredService<IEntitlementSource>(),
                sp.GetRequiredService<IActiveGenerationPointer>(),
                OfflineDemoSeeder.Tenant,
                OfflineDemoSeeder.Subject));

        services.AddSmartDocsApiRetrieval(configuration);
        services.AddSmartDocsApiPipeline(configuration);

        if (profile.RequiresAuthentication)
        {
            AddJwtBearer(services, choices);
        }
        else
        {
            // No scheme: OfflineDemo's principal is the fixed demo subject. The services are
            // still registered, so the host's UseAuthentication / UseAuthorization run unchanged.
            services.AddAuthentication();
        }
        services.AddAuthorization();
    }

    private static void AddEntitlements(IServiceCollection services, CompositionChoices choices)
    {
        switch (choices.EntitlementSource)
        {
            case EntitlementSources.InMemory:
                // The demo subject sees the whole demo corpus (Internal), in no group.
                var demo = new InMemoryEntitlementSource();
                demo.Set(OfflineDemoSeeder.Tenant, OfflineDemoSeeder.Subject,
                    new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
                services.AddSingleton(demo);
                services.AddSingleton<IEntitlementSource>(demo);
                break;

            case EntitlementSources.File:
                // Editing the file IS the revocation (reload <= 2 s, then the guard's TTL).
                var path = choices.EntitlementsFile!;
                services.AddSingleton<IEntitlementSource>(_ => FileEntitlementSource.Open(path));
                break;

            case EntitlementSources.Claims:
                // Entitlements straight from the token: the revocation SLA is the token lifetime
                // plus the guard's entitlement cache TTL (the cache is keyed by subject).
                services.AddSingleton<IEntitlementSource>(sp =>
                {
                    var http = sp.GetRequiredService<IHttpContextAccessor>();
                    return new ClaimsEntitlementSource(() => http.HttpContext?.User);
                });
                break;
        }
    }

    private static void AddRegistries(IServiceCollection services, CompositionProfile profile, CompositionChoices choices)
    {
        if (profile.MinimumRegistryDurability == RegistryDurability.Volatile)
        {
            // OfflineDemo is its own (only) writer: it publishes the demo corpus at startup.
            var documents = new InMemoryDocumentRegistry();
            services.AddSingleton<IDocumentRegistry>(documents);
            services.AddSingleton<IDocumentRegistryReader>(documents);
            services.AddSingleton<IIndexGenerationRegistry>(new InMemoryIndexGenerationRegistry(choices.Alias));
            services.AddSingleton<OfflineDemoSeeder>();
            services.AddHostedService(sp => sp.GetRequiredService<OfflineDemoSeeder>());
            services.AddSingleton(sp => sp.GetRequiredService<OfflineDemoSeeder>().Publication);
            return;
        }

        // Durable: the reindex job is the single writer; this host only reads, lock-free.
        var registryDirectory = choices.RegistryDirectory!;
        var generationsDirectory = choices.GenerationsDirectory!;
        services.AddSingleton<IDocumentRegistryReader>(_ =>
            FileDocumentRegistryReader.OpenAsync(registryDirectory).GetAwaiter().GetResult());
        services.AddSingleton<IIndexGenerationRegistry>(_ => FileIndexGenerationRegistryReader.Open(generationsDirectory));
    }

    private static void AddPointer(IServiceCollection services, CompositionProfile profile, CompositionChoices choices)
    {
        if (choices.PointerKind == PointerKinds.InMemory)
        {
            // Unset until OfflineDemoSeeder publishes the first generation (a pointer CAS).
            services.AddSingleton<IActiveGenerationPointer>(new InMemoryActiveGenerationPointer());
            return;
        }

        Func<IServiceProvider, IActiveGenerationPointer> inner = choices.PointerKind switch
        {
            PointerKinds.File => _ => new FileActiveGenerationPointer(choices.GenerationsDirectory!),
            PointerKinds.QdrantAlias => sp => new QdrantAliasGenerationPointer(sp.GetRequiredService<QdrantClient>(), choices.Alias),
            PointerKinds.AzureSearchAlias => sp => new AzureSearchAliasGenerationPointer(
                sp.GetRequiredService<Azure.Search.Documents.Indexes.SearchIndexClient>(), choices.Alias),
            PointerKinds.PostgresRow => _ => new PostgresGenerationPointer(
                Npgsql.NpgsqlDataSource.Create(choices.PostgresConnectionString!), choices.Alias, ownsDataSource: true),
            _ => throw new InvalidOperationException($"{profile.Name} cannot compose the pointer '{choices.PointerKind}'."),
        };

        // Read at most once a second; a request pinned from a stale read stays on the previous
        // generation, which remains queryable through the lifecycle's retention period.
        services.AddSingleton<IActiveGenerationPointer>(sp => new CachingActiveGenerationPointer(inner(sp)));
    }

    private static void AddJwtBearer(IServiceCollection services, CompositionChoices choices)
    {
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                // Keep the token's own claim names ('tid', 'sub', 'groups'): the scope factory reads them.
                o.MapInboundClaims = false;
                o.Audience = choices.Audience;
                if (choices.SigningKey is { } key)
                {
                    // LocalReference only (the validator refuses it elsewhere): a shared HS256 key,
                    // for a developer box or a staging smoke test without an identity provider.
                    o.TokenValidationParameters = new TokenValidationParameters
                    {
                        // The validator requires an issuer with a signing key.
                        ValidateIssuer = true,
                        ValidIssuer = choices.Issuer,
                        ValidateLifetime = true,
                        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                    };
                }
                else
                {
                    o.Authority = choices.Authority;
                }

                // Every accepted 'aud': the App ID URI (v1.0 tokens) and the client id (v2.0 tokens).
                o.TokenValidationParameters.ValidateAudience = true;
                o.TokenValidationParameters.ValidAudience = choices.Audience;
                o.TokenValidationParameters.ValidAudiences = choices.ValidAudiences;
            });
    }
}
