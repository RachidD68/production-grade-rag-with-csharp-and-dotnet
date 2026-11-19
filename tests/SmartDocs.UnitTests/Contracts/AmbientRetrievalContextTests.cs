using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using static SmartDocs.UnitTests.Contracts.AuthorizationFixtures;

namespace SmartDocs.UnitTests.Contracts;

public sealed class AmbientRetrievalContextTests
{
    private readonly AmbientRetrievalContextAccessor _accessor = new();

    [Fact]
    public async Task The_context_flows_across_await_and_Task_Run()
    {
        var ctx = Context();
        using var scope = AmbientRetrievalContextAccessor.Begin(ctx);

        await Task.Yield();
        Assert.Same(ctx, _accessor.Current);

        var seenInside = await Task.Run(async () =>
        {
            await Task.Delay(1);
            return _accessor.Current;
        });

        Assert.Same(ctx, seenInside);
        Assert.Same(ctx, scope.Context);
    }

    [Fact]
    public void Nested_begin_of_the_same_context_is_allowed_and_a_no_op()
    {
        var ctx = Context();
        using var outer = AmbientRetrievalContextAccessor.Begin(ctx);

        using (var inner = AmbientRetrievalContextAccessor.Begin(ctx))
        {
            Assert.Same(ctx, inner.Context);
        }

        Assert.Same(ctx, _accessor.Current);
    }

    [Fact]
    public void Beginning_a_different_request_while_one_is_active_throws()
    {
        using var outer = AmbientRetrievalContextAccessor.Begin(Context(requestId: "req-1"));

        Assert.Throws<InvalidOperationException>(() => AmbientRetrievalContextAccessor.Begin(Context(requestId: "req-2")));
        Assert.Equal("req-1", _accessor.Current!.RequestId);
    }

    [Fact]
    public void Dispose_restores_the_outer_value()
    {
        Assert.Null(_accessor.Current);
        var first = Context(groups: ["hr"]);
        var refreshed = first.WithEntitlements(Grants("Internal"));

        using (AmbientRetrievalContextAccessor.Begin(first))
        {
            using (AmbientRetrievalContextAccessor.Begin(refreshed))   // same request, new entitlements
            {
                Assert.Same(refreshed, _accessor.Current);
            }
            Assert.Same(first, _accessor.Current);
        }

        Assert.Null(_accessor.Current);
    }

    [Fact]
    public async Task Two_parallel_flows_do_not_see_each_other()
    {
        var gate = new Barrier(2);

        async Task<string?> Flow(string requestId)
        {
            await Task.Yield();
            using var scope = AmbientRetrievalContextAccessor.Begin(Context(requestId: requestId));
            gate.SignalAndWait(TimeSpan.FromSeconds(5));
            await Task.Delay(5);
            return _accessor.Current?.RequestId;
        }

        var results = await Task.WhenAll(Task.Run(() => Flow("req-a")), Task.Run(() => Flow("req-b")));

        Assert.Equal("req-a", results[0]);
        Assert.Equal("req-b", results[1]);
        Assert.Null(_accessor.Current);
    }

    [Fact]
    public void A_flow_that_outlives_its_scope_loses_the_context()
    {
        Func<RetrievalContext?> leaked;
        using (AmbientRetrievalContextAccessor.Begin(Context()))
        {
            var captured = ExecutionContext.Capture()!;
            leaked = () =>
            {
                RetrievalContext? seen = null;
                ExecutionContext.Run(captured, _ => seen = _accessor.Current, null);
                return seen;
            };
            Assert.NotNull(leaked());
        }

        Assert.Null(leaked());   // denied by default once the request scope is over
    }

    [Fact]
    public async Task Demo_factory_scope_is_visible_to_the_caller_after_await()
    {
        var (factory, _, _) = Demo();

        using var scope = await factory.BeginAsync(principal: null, "req-1");

        Assert.Same(scope.Context, _accessor.Current);
        Assert.Equal(("contoso-demo", "demo-user", "req-1"), (scope.Context.TenantId, scope.Context.SubjectId, scope.Context.RequestId));
        Assert.Equal(("g-1", "smartdocs__g-1"), (scope.Context.IndexGeneration, scope.Context.PhysicalIndexName));
    }

    [Fact]
    public async Task Demo_factory_resolves_entitlements_and_the_generation_on_every_call()
    {
        var (factory, entitlements, pointer) = Demo();

        string firstGeneration, firstPolicy;
        using (var first = await factory.BeginAsync(null, "req-1"))
        {
            firstGeneration = first.Context.IndexGeneration;
            firstPolicy = first.Context.AclPolicyVersion;
        }

        var g2 = new IndexGeneration("g-2", IndexGenerationState.Published, "smartdocs__g-2",
            new IndexGenerationSpec(new EmbeddingProfile("m", 4, "cosine"), "c", [], "v1"), 1, DateTimeOffset.UnixEpoch, []);
        Assert.True(await pointer.TryCompareAndSwapAsync(await pointer.ReadAsync(), g2));
        entitlements.Revoke("contoso-demo", "demo-user", "hr");

        using var second = await factory.BeginAsync(null, "req-2");

        Assert.Equal("g-1", firstGeneration);
        Assert.Equal(("g-2", "smartdocs__g-2"), (second.Context.IndexGeneration, second.Context.PhysicalIndexName));
        Assert.NotEqual(firstPolicy, second.Context.AclPolicyVersion);
        Assert.DoesNotContain("hr", second.Context.Groups);
    }

    [Fact]
    public async Task Demo_factory_denies_an_unknown_or_disabled_subject_and_an_unset_pointer()
    {
        var (factory, entitlements, _) = Demo();
        entitlements.Disable("contoso-demo", "demo-user");

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(null, "req-1"));
        Assert.Null(_accessor.Current);

        var unknown = new DemoRetrievalScopeFactory(new InMemoryEntitlementSource(), new InMemoryActiveGenerationPointer(new ActiveGeneration("g-1", "s", "1")));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await unknown.BeginAsync(null, "req-1"));

        var unset = new DemoRetrievalScopeFactory(entitlements, new InMemoryActiveGenerationPointer());
        entitlements.Set("contoso-demo", "demo-user", Grants("Internal"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unset.BeginAsync(null, "req-1"));
        Assert.Null(_accessor.Current);
    }

    [Fact]
    public async Task A_failed_begin_inside_an_active_scope_keeps_the_outer_context()
    {
        var outerCtx = Context(requestId: "req-1");
        using var outer = AmbientRetrievalContextAccessor.Begin(outerCtx);
        var failing = new DemoRetrievalScopeFactory(new InMemoryEntitlementSource(), new InMemoryActiveGenerationPointer(new ActiveGeneration("g-1", "s", "1")));

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await failing.BeginAsync(null, "req-1"));

        Assert.Same(outerCtx, _accessor.Current);
    }

    private static (DemoRetrievalScopeFactory Factory, InMemoryEntitlementSource Entitlements, InMemoryActiveGenerationPointer Pointer) Demo()
    {
        var entitlements = new InMemoryEntitlementSource();
        entitlements.Set("contoso-demo", "demo-user", Grants("Internal", null, null, "hr"));
        var pointer = new InMemoryActiveGenerationPointer(new ActiveGeneration("g-1", "smartdocs__g-1", "1"));
        return (new DemoRetrievalScopeFactory(entitlements, pointer), entitlements, pointer);
    }
}
