using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Registry;
using SmartDocs.Reranking.DependencyInjection;
using SmartDocs.Security;
using SmartDocs.Security.Abstractions;
using SmartDocs.Security.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>DI: <c>AddSmartDocsDisclosureGuard()</c>, and <c>AddSmartDocsReranking()</c> guarding a hosted reranker.</summary>
public sealed class AuthorizationRegistrationTests
{
    [Fact]
    public async Task AddSmartDocsDisclosureGuard_registers_the_full_guard_and_the_ambient_accessor()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEntitlementSource>(new InMemoryEntitlementSource());
        services.AddSingleton<ISecurityAlertSink>(new CapturingAlertSink());
        services.AddSingleton<IDocumentRegistryReader>(new InMemoryDocumentRegistry());
        services.AddSmartDocsDisclosureGuard(new DisclosureGuardOptions { EntitlementCacheTtl = TimeSpan.FromSeconds(5) });
        await using var sp = services.BuildServiceProvider();

        var guard = Assert.IsType<DisclosureGuard>(sp.GetRequiredService<IDisclosureGuard>());
        Assert.IsType<AmbientRetrievalContextAccessor>(sp.GetRequiredService<IRetrievalContextAccessor>());
        Assert.Equal(TimeSpan.FromSeconds(5), guard.RevocationSla);
    }

    [Fact]
    public async Task AddSmartDocsDisclosureGuard_without_a_registry_fails_closed_at_resolve()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEntitlementSource>(new InMemoryEntitlementSource());
        services.AddSingleton<ISecurityAlertSink>(new CapturingAlertSink());
        services.AddSmartDocsDisclosureGuard();
        await using var sp = services.BuildServiceProvider();

        Assert.Throws<ArgumentException>(() => sp.GetRequiredService<IDisclosureGuard>());
    }

    [Fact]
    public async Task With_a_guard_registered_the_llm_reranker_only_sees_authorized_candidates()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        var prompts = new List<string>();
        var services = new ServiceCollection();
        services.AddOptions<SmartDocsOptions>().Configure(o => o.Reranking.Mode = "llm");
        services.AddSingleton<IChatClient>(new StubChatClient(p =>
        {
            lock (prompts)
            {
                prompts.Add(p);
            }
            return "0.8";
        }));
        services.AddSingleton<IRetriever>(new FixedRetriever(Hit(theirs), Hit(mine)));
        services.AddSingleton<IDisclosureGuard>(world.Guard);
        services.AddSingleton<IRetrievalContextAccessor>(world.Accessor);
        services.AddSmartDocsReranking();
        await using var sp = services.BuildServiceProvider();

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            hits = await sp.GetRequiredService<IRetriever>().RetrieveAsync("policy", 2);
        }

        Assert.Equal("mine", Assert.Single(hits).Chunk.Text);
        Assert.Single(prompts);
        Assert.DoesNotContain("theirs", prompts[0], StringComparison.Ordinal);
    }

    private sealed class FixedRetriever(params RetrievalResult[] rows) : IRetriever
    {
        public string Strategy => "fixed";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([.. rows.Take(topK)]);
    }
}
