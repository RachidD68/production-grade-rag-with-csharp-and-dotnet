using System.Collections.Immutable;
using System.Security.Claims;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Security.Authorization;
using static SmartDocs.UnitTests.Authorization.EntitlementSourceTests;

namespace SmartDocs.UnitTests.Authorization;

/// <summary><see cref="ClaimsRetrievalScopeFactory"/>: the principal names the subject; the entitlement source decides what it sees.</summary>
public sealed class ClaimsRetrievalScopeFactoryTests
{
    private static readonly ActiveGeneration G1 = new("g-20261119-001", "smartdocs__g-20261119-001", "1");

    [Fact]
    public async Task Builds_the_context_from_the_tenant_and_subject_claims_and_the_source_and_pins_the_generation()
    {
        var source = new InMemoryEntitlementSource();
        var grants = new Entitlements(new SecurityContext("Restricted", "Paris"), ImmutableHashSet.Create(StringComparer.Ordinal, "hr"));
        source.Set("tenant-a", "alice", grants);
        var factory = new ClaimsRetrievalScopeFactory(source, new InMemoryActiveGenerationPointer(G1), new ClaimsRetrievalContextOptions());
        // The token claims a higher clearance: the entitlement source, not the token, decides.
        var principal = Principal(("tid", "tenant-a"), (ClaimTypes.NameIdentifier, "alice"), ("clearance", "Confidential"));
        var accessor = new AmbientRetrievalContextAccessor();

        await using (var scope = await factory.BeginAsync(principal, "trace-1"))
        {
            var ctx = scope.Context;
            Assert.Same(ctx, accessor.Current);
            Assert.Equal("tenant-a", ctx.TenantId);
            Assert.Equal("alice", ctx.SubjectId);
            Assert.Equal(grants.Security, ctx.Security);
            Assert.Equal(grants.PolicyVersion, ctx.AclPolicyVersion);
            Assert.Equal(G1.GenerationId, ctx.IndexGeneration);
            Assert.Equal(G1.PhysicalIndexName, ctx.PhysicalIndexName);
            Assert.Equal("trace-1", ctx.RequestId);
        }

        Assert.Null(accessor.Current);
    }

    [Fact]
    public async Task Falls_back_to_the_sub_claim_and_honours_custom_claim_names()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
        var factory = new ClaimsRetrievalScopeFactory(source, new InMemoryActiveGenerationPointer(G1),
            new ClaimsRetrievalContextOptions { TenantClaim = "http://schemas.microsoft.com/identity/claims/tenantid" });

        await using var scope = await factory.BeginAsync(
            Principal(("http://schemas.microsoft.com/identity/claims/tenantid", "tenant-a"), ("sub", "alice")), "trace-2");

        Assert.Equal("alice", scope.Context.SubjectId);
    }

    [Fact]
    public async Task Anonymous_tenantless_unknown_and_disabled_principals_are_refused()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
        source.Set("tenant-a", "carol", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty, Disabled: true));
        var factory = new ClaimsRetrievalScopeFactory(source, new InMemoryActiveGenerationPointer(G1), new ClaimsRetrievalContextOptions());
        var accessor = new AmbientRetrievalContextAccessor();

        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(null, "r1"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(new ClaimsPrincipal(new ClaimsIdentity()), "r2"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(Principal(("sub", "alice")), "r3"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(Principal(("tid", "tenant-a")), "r4"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(Principal(("tid", "tenant-a"), ("sub", "mallory")), "r5"));
        await Assert.ThrowsAsync<RetrievalContextRequiredException>(async () => await factory.BeginAsync(Principal(("tid", "tenant-a"), ("sub", "carol")), "r6"));

        Assert.Null(accessor.Current);
    }

    [Fact]
    public async Task An_unset_pointer_is_an_operational_error_not_a_silent_default()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
        var factory = new ClaimsRetrievalScopeFactory(source, new InMemoryActiveGenerationPointer(), new ClaimsRetrievalContextOptions());

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await factory.BeginAsync(Principal(("tid", "tenant-a"), ("sub", "alice")), "r1"));
    }

    [Fact]
    public async Task The_context_flows_into_awaits_and_Task_Run_after_BeginAsync()
    {
        var source = new InMemoryEntitlementSource();
        source.Set("tenant-a", "alice", new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty));
        var factory = new ClaimsRetrievalScopeFactory(source, new InMemoryActiveGenerationPointer(G1), new ClaimsRetrievalContextOptions());
        var accessor = new AmbientRetrievalContextAccessor();

        await using var scope = await factory.BeginAsync(Principal(("tid", "tenant-a"), ("sub", "alice")), "r1");
        await Task.Yield();
        var seen = await Task.Run(() => accessor.Current);

        Assert.Same(scope.Context, seen);
    }
}
