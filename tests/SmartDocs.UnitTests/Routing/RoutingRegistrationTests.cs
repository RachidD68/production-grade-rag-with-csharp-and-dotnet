using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Retrieval.VectorStores;
using SmartDocs.Routing.DependencyInjection;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Routing;

/// <summary>
/// Lifetime guarantees for <c>AddSmartDocsRouting</c>.
/// </summary>
/// <remarks>
/// The first edition gave <see cref="SelfQueryRetriever"/> a <see cref="SecurityContext"/>,
/// so the retriever had to be scoped: a singleton captured the FIRST request's clearance
/// and served every later caller under it. It now reads the ambient
/// <see cref="RetrievalContext"/> through the singleton-safe
/// <see cref="IRetrievalContextAccessor"/>, so one shared instance serves every request
/// under that request's own context. These tests pin both halves of that claim.
/// </remarks>
public sealed class RoutingRegistrationTests
{
    private static ServiceCollection BaseServices(InMemoryVectorStore? store = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClient>(new StubChatClient(_ => "{}"));
        services.AddSingleton<IVectorStore>(store ?? new InMemoryVectorStore("test"));
        services.AddSingleton<IEmbeddingService>(new EmbeddingService(
            new StubEmbeddingGenerator(_ => [1f, 0f]),
            "stub-model",
            1,
            NullLogger<EmbeddingService>.Instance));
        return services;
    }

    [Fact]
    public void Container_validates_and_registers_the_ambient_accessor()
    {
        var services = BaseServices();
        services.AddSmartDocsRouting();

        // ValidateOnBuild + ValidateScopes is what catches a captive dependency.
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.NotNull(provider.GetRequiredService<SelfQueryRetriever>());
        Assert.IsType<AmbientRetrievalContextAccessor>(provider.GetRequiredService<IRetrievalContextAccessor>());
        Assert.Contains(provider.GetServices<IRetriever>(), r => r.Strategy == "self-query");
    }

    [Fact]
    public void A_host_supplied_accessor_is_kept()
    {
        var services = BaseServices();
        var accessor = new AmbientRetrievalContextAccessor();
        services.AddSingleton<IRetrievalContextAccessor>(accessor);
        services.AddSmartDocsRouting();

        var provider = services.BuildServiceProvider();

        Assert.Same(accessor, provider.GetRequiredService<IRetrievalContextAccessor>());
    }

    [Fact]
    public async Task One_shared_retriever_serves_each_request_under_its_own_context()
    {
        var store = new InMemoryVectorStore("test");
        await store.UpsertAsync([Row("a-doc", "tenant-a"), Row("b-doc", "tenant-b")]);
        var services = BaseServices(store);
        services.AddSmartDocsRouting();
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var first = provider.GetRequiredService<SelfQueryRetriever>();
        var second = provider.GetRequiredService<SelfQueryRetriever>();
        Assert.Same(first, second);

        async Task<string> ForTenant(string tenant)
        {
            using var scope = AmbientRetrievalContextAccessor.Begin(Context(tenant));
            return Assert.Single(await first.RetrieveAsync("policy", 5)).Chunk.DocumentId;
        }

        Assert.Equal("a-doc", await ForTenant("tenant-a"));
        Assert.Equal("b-doc", await ForTenant("tenant-b"));
    }

    private static readonly float[] Unit = [1f, 0f];

    private static EmbeddedChunk Row(string documentId, string tenant)
    {
        var meta = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "a",
            new DateOnly(2026, 1, 1), "t")
        { TenantId = tenant };
        return new EmbeddedChunk(new DocumentChunk(documentId + "#0", documentId, 0, "text", 0, 4, meta), Unit, "stub");
    }

    private static RetrievalContext Context(string tenant)
    {
        var e = new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty);
        return new RetrievalContext
        {
            TenantId = tenant,
            SubjectId = "user-" + tenant,
            Security = e.Security,
            AclPolicyVersion = e.PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = "req-" + tenant,
        };
    }
}
