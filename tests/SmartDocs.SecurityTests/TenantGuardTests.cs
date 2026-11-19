using System.Collections.Immutable;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Security.Retrieval;

namespace SmartDocs.SecurityTests;

public sealed class TenantGuardTests
{
    private static readonly DocumentMetadata Meta = new(
        Id: "d", Silo: "s", Department: "dep", Office: "off",
        ConfidentialityLevel: "Internal", DocumentType: "Policy", FiscalYear: 2026,
        Author: "a", LastModified: new DateOnly(2026, 1, 1), Title: "t");

    private static RetrievalResult Result(string chunkId)
        => new(new DocumentChunk(chunkId, "d", 0, "text", 0, 4, Meta), Score: 0.9);

    [Fact]
    public async Task Cross_tenant_chunk_is_dropped_and_incident_raised()
    {
        var index = new DictionaryTenantIndex(new Dictionary<string, string>
        {
            ["mine"] = "tenant-A",
            ["theirs"] = "tenant-B",
        });
        var sink = new CapturingAlertSink();
        var guard = new TenantGuard(index, sink);

        var survivors = await guard.VerifyAsync(
            [Result("mine"), Result("theirs")],
            expectedTenant: "tenant-A",
            CancellationToken.None);

        Assert.Single(survivors);
        Assert.Equal("mine", survivors[0].Chunk.ChunkId);
        var incident = Assert.Single(sink.Incidents);
        Assert.Equal("tenant-leak-prevented", incident.Kind);
    }

    [Fact]
    public async Task Unknown_chunk_is_dropped()
    {
        var index = new DictionaryTenantIndex(new Dictionary<string, string> { ["mine"] = "tenant-A" });
        var sink = new CapturingAlertSink();
        var guard = new TenantGuard(index, sink);

        var survivors = await guard.VerifyAsync(
            [Result("ghost")], expectedTenant: "tenant-A", CancellationToken.None);

        Assert.Empty(survivors);
        Assert.Single(sink.Incidents);
    }

    [Fact]
    public async Task Same_tenant_chunk_survives_without_incident()
    {
        var index = new DictionaryTenantIndex(new Dictionary<string, string> { ["mine"] = "tenant-A" });
        var sink = new CapturingAlertSink();
        var guard = new TenantGuard(index, sink);

        var survivors = await guard.VerifyAsync(
            [Result("mine")], expectedTenant: "tenant-A", CancellationToken.None);

        Assert.Single(survivors);
        Assert.Empty(sink.Incidents);
    }

    private static RetrievalResult Stamped(string tenant, string chunkId = "doc-1#0", string version = "v1")
        => new(new DocumentChunk(chunkId, "doc-1", 0, "text", 0, 4, Meta with { TenantId = tenant, DocumentVersion = version }), Score: 0.9);

    private static RetrievalContext Context(string tenant)
    {
        var e = new Entitlements(new SecurityContext("Internal"), ImmutableHashSet<string>.Empty);
        return new RetrievalContext
        {
            TenantId = tenant,
            SubjectId = "alice",
            Security = e.Security,
            AclPolicyVersion = e.PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = "req-1",
        };
    }

    [Fact]
    public async Task Ownership_from_the_registry_overrides_the_payload_and_a_mismatch_is_WrongTenant_with_an_incident()
    {
        var sink = new CapturingAlertSink();
        var guard = new TenantGuard(sink);
        var mine = Stamped("tenant-A");
        var claimsMine = Stamped("tenant-A", "doc-2#0");
        var owners = new Dictionary<StorageKey, string?>
        {
            [mine.Chunk.StorageKey] = "tenant-A",
            [claimsMine.Chunk.StorageKey] = "tenant-B",   // the payload says A; the independent index says B
        };

        var verdict = await guard.VerifyAsync([mine, claimsMine], Context("tenant-A"), owners, requireOwnership: true);

        Assert.Same(mine, Assert.Single(verdict.Owned));
        var denied = Assert.Single(verdict.Denied);
        Assert.Equal(DenialReason.WrongTenant, denied.Reason);
        Assert.Equal("doc-2#0", denied.Evidence.ChunkId);
        var incident = Assert.Single(sink.Incidents);
        Assert.Equal("tenant-leak-prevented", incident.Kind);
        Assert.DoesNotContain("text", incident.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_owner_is_UnknownOwnership_only_when_the_index_is_required()
    {
        var sink = new CapturingAlertSink();
        var guard = new TenantGuard(sink);
        var stray = Stamped("tenant-A");
        var owners = new Dictionary<StorageKey, string?> { [stray.Chunk.StorageKey] = null };

        var strict = await guard.VerifyAsync([stray], Context("tenant-A"), owners, requireOwnership: true);
        var lenient = await guard.VerifyAsync([stray], Context("tenant-A"), new Dictionary<StorageKey, string?>(), requireOwnership: false);

        Assert.Equal(DenialReason.UnknownOwnership, Assert.Single(strict.Denied).Reason);
        Assert.Same(stray, Assert.Single(lenient.Owned));
        Assert.Empty(sink.Incidents);
    }
}
