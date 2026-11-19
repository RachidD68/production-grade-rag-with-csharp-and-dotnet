using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Authorization;
using SmartDocs.Routing;
using SmartDocs.UnitTests.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Routing;

/// <summary>
/// <see cref="HybridRouter"/> with a guard: the structural leg (its own index) and the
/// fused leg cross the <see cref="DisclosureBoundary.VectorSearch"/> exit check through
/// <see cref="AuthorizingRetriever"/>; the vector leg reads through the authorized store.
/// </summary>
public sealed class HybridRouterAuthorizationTests
{
    private sealed class FixedRoute(string destination) : IRouteClassifier
    {
        public Task<RouteClassification> ClassifyAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RouteClassification(destination));
    }

    [Theory]
    [InlineData("structural")]
    [InlineData("both")]
    public async Task Legs_with_their_own_index_never_return_another_tenants_row(string destination)
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        var leg = new FixedRetriever(Hit(theirs), Hit(mine));
        var router = new HybridRouter(new FixedRoute(destination), leg, new FixedRetriever(), leg, world.Accessor, world.Guard);

        IReadOnlyList<RetrievalResult> hits;
        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            hits = await router.RetrieveAsync("§17 policy", 5);
        }

        Assert.Equal("mine", Assert.Single(hits).Chunk.Text);
    }

    [Fact]
    public async Task Without_a_context_a_guarded_leg_is_refused_before_it_runs()
    {
        var world = new AuthorizationWorld();
        var leg = new FixedRetriever();
        var router = new HybridRouter(new FixedRoute("structural"), leg, new FixedRetriever(), leg, world.Accessor, world.Guard);

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => router.RetrieveAsync("§17", 3));
        Assert.Equal(0, leg.Calls);
    }

    [Fact]
    public async Task The_vector_leg_is_not_guarded_twice()
    {
        var world = new AuthorizationWorld();
        var alice = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var counting = new CountingGuard(world.Guard);
        var router = new HybridRouter(new FixedRoute("vector"), new FixedRetriever(), new FixedRetriever(Hit(mine)), new FixedRetriever(), world.Accessor, counting);

        using (AmbientRetrievalContextAccessor.Begin(alice))
        {
            Assert.Single(await router.RetrieveAsync("policy", 3));
        }

        Assert.Equal(0, counting.Calls);
    }

    private sealed class CountingGuard(IDisclosureGuard inner) : IDisclosureGuard
    {
        public int Calls { get; private set; }

        public ValueTask<DisclosureResult> AuthorizeAsync(DisclosureBoundary boundary, RetrievalContext context,
            IReadOnlyList<RetrievalResult> candidates, CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.AuthorizeAsync(boundary, context, candidates, cancellationToken);
        }
    }
}
