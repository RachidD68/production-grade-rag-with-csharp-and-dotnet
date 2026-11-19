using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Registry;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using SmartDocs.Security.ContentSafety;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.Security;

/// <summary>
/// DI helpers for wiring the SmartDocs injection-detection defenses.
/// </summary>
public static class SecurityServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="IInjectionDetector"/>. By default the fully
    /// offline <see cref="HeuristicInjectionDetector"/> is used; set
    /// <paramref name="usePromptShields"/> to true to register the Azure
    /// Content Safety <b>Prompt Shields</b>-backed <see cref="PromptShieldDetector"/>
    /// instead — that path additionally requires a configured <see cref="HttpClient"/>
    /// (base address = Content Safety endpoint, plus a bearer/key auth header) to be
    /// supplied by the caller (the library stays credential-agnostic).
    /// </summary>
    public static IServiceCollection AddSmartDocsInjectionDetection(
        this IServiceCollection services,
        bool usePromptShields = false)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (usePromptShields)
        {
            services.TryAddSingleton<IInjectionDetector, PromptShieldDetector>();
        }
        else
        {
            services.TryAddSingleton<IInjectionDetector, HeuristicInjectionDetector>();
        }

        return services;
    }

    /// <summary>
    /// Registers the full <see cref="DisclosureGuard"/> as the <see cref="IDisclosureGuard"/>,
    /// with a registry-backed <see cref="TenantGuard"/> and the ambient
    /// <see cref="AmbientRetrievalContextAccessor"/> as the <see cref="IRetrievalContextAccessor"/>.
    /// </summary>
    /// <remarks>
    /// The composition supplies an <see cref="IEntitlementSource"/> (which names its
    /// revocation SLA), an <see cref="ISecurityAlertSink"/> and, unless
    /// <see cref="DisclosureGuardOptions.RequireOwnershipIndex"/> is turned off, an
    /// <see cref="IDocumentRegistryReader"/>; resolving the guard without them throws.
    /// An optional <see cref="TimeProvider"/> registration drives the entitlement TTL.
    /// </remarks>
    /// <param name="services">The DI container being built.</param>
    /// <param name="options">TTL and ownership settings; the defaults (30 s, ownership required) when null.</param>
    public static IServiceCollection AddSmartDocsDisclosureGuard(
        this IServiceCollection services,
        DisclosureGuardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var resolved = options ?? new DisclosureGuardOptions();

        services.TryAddSingleton<IRetrievalContextAccessor, AmbientRetrievalContextAccessor>();
        services.TryAddSingleton(sp => new TenantGuard(
            sp.GetRequiredService<ISecurityAlertSink>(),
            sp.GetService<ILogger<TenantGuard>>()));
        services.TryAddSingleton<IDisclosureGuard>(sp => new DisclosureGuard(
            sp.GetRequiredService<IEntitlementSource>(),
            sp.GetService<IDocumentRegistryReader>(),
            sp.GetRequiredService<TenantGuard>(),
            sp.GetRequiredService<ISecurityAlertSink>(),
            resolved,
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<DisclosureGuard>>()));
        return services;
    }
}
