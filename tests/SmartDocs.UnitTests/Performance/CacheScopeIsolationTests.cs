using System.Collections.Immutable;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// F07: the response and retrieval caches must never serve one caller's entry
/// to a caller with a different access scope. The partition is the request's
/// <see cref="RetrievalContext.PartitionKey"/>: tenant, clearance, office, silo,
/// groups, ACL policy version and pinned index generation.
/// </summary>
public sealed class CacheScopeIsolationTests
{
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    private static readonly RetrievalResult[] Corpus =
    [
        new(Chunk("tenant-a", "hr-001", "Internal", "Bonus policy overview"), 0.9),
        new(Chunk("tenant-a", "fin-009", "Confidential", "Executive bonus pool"), 0.8),
        new(Chunk("tenant-b", "hr-001", "Internal", "Tenant B bonus rules"), 0.7),
    ];

    internal static RetrievalContext Ctx(
        string clearance,
        string tenant = "tenant-a",
        string? office = null,
        string? silo = null,
        string generation = "g-1",
        string policyVersion = "acl:0000000000000001",
        params string[] groups) => new()
        {
            TenantId = tenant,
            SubjectId = "subject-" + tenant,
            Security = new SecurityContext(clearance, office, silo),
            Groups = groups.ToImmutableHashSet(StringComparer.Ordinal),
            AclPolicyVersion = policyVersion,
            IndexGeneration = generation,
            PhysicalIndexName = "smartdocs__" + generation,
            RequestId = "req-" + Guid.NewGuid().ToString("N"),
        };

    private static RetrievalContextCacheScope ScopeFor(RetrievalContext? context) =>
        new(new FixedAccessor(context));

    private static MemoryDistributedCache NewCache() =>
        new(Options.Create(new MemoryDistributedCacheOptions()));

    private static DocumentChunk Chunk(string tenant, string docId, string level, string text)
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", level, "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x")
        {
            TenantId = tenant,
            DocumentVersion = "sha-" + tenant,
            IndexGeneration = "g-1",
        };
        return new DocumentChunk(docId + "#0", docId, 0, text, 0, text.Length, meta);
    }

    [Fact]
    public async Task RetrievalCache_two_clearances_asking_the_same_question_never_share_an_entry()
    {
        var shared = NewCache();
        var confidential = new ContextScopedRetriever(Ctx("Confidential"));
        var internalOnly = new ContextScopedRetriever(Ctx("Internal"));
        var confidentialCache = new RetrievalCache(confidential, shared, ScopeFor(confidential.Context));
        var internalCache = new RetrievalCache(internalOnly, shared, ScopeFor(internalOnly.Context));

        await confidentialCache.RetrieveAsync("bonus policy", topK: 5);
        var got = await internalCache.RetrieveAsync("Bonus policy ", topK: 5);

        Assert.DoesNotContain(got, r => r.Chunk.Metadata.ConfidentialityLevel == "Confidential");
        Assert.Equal(1, internalOnly.Calls);
    }

    [Fact]
    public async Task Two_tenants_with_the_same_clearance_asking_the_same_question_get_two_entries()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var tenantA = new ContextScopedRetriever(Ctx("Internal", tenant: "tenant-a"));
        var tenantB = new ContextScopedRetriever(Ctx("Internal", tenant: "tenant-b"));
        await new RetrievalCache(tenantA, recording, ScopeFor(tenantA.Context)).RetrieveAsync("bonus policy", topK: 5);
        var got = await new RetrievalCache(tenantB, recording, ScopeFor(tenantB.Context)).RetrieveAsync("bonus policy", topK: 5);

        Assert.Equal(1, tenantB.Calls);
        Assert.All(got, r => Assert.Equal("tenant-b", r.Chunk.Metadata.TenantId));
        Assert.Equal(2, recording.SetKeys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task ResponseCache_two_tenants_asking_the_same_question_never_share_an_answer()
    {
        var shared = NewCache();
        var tenantA = new ContextScopedPipeline(Ctx("Internal", tenant: "tenant-a"));
        var tenantB = new ContextScopedPipeline(Ctx("Internal", tenant: "tenant-b"));
        await new ResponseCache(tenantA, shared, ScopeFor(tenantA.Context), Identity).AskAsync("bonus policy");
        var got = await new ResponseCache(tenantB, shared, ScopeFor(tenantB.Context), Identity).AskAsync("bonus policy");

        Assert.Equal(1, tenantB.AskCalls);
        Assert.DoesNotContain("overview", got.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResponseCache_two_clearances_asking_the_same_question_never_share_an_entry()
    {
        var shared = NewCache();
        var confidential = new ContextScopedPipeline(Ctx("Confidential"));
        var internalOnly = new ContextScopedPipeline(Ctx("Internal"));
        var confidentialCache = new ResponseCache(confidential, shared, ScopeFor(confidential.Context), Identity);
        var internalCache = new ResponseCache(internalOnly, shared, ScopeFor(internalOnly.Context), Identity);

        await confidentialCache.AskAsync("bonus policy");
        var got = await internalCache.AskAsync("Bonus policy ");

        Assert.DoesNotContain(got.Sources, r => r.Chunk.Metadata.ConfidentialityLevel == "Confidential");
        Assert.DoesNotContain("Executive", got.Answer, StringComparison.Ordinal);
        Assert.Equal(1, internalOnly.AskCalls);
    }

    [Fact]
    public async Task RetrievalCache_revoked_clearance_forces_a_miss()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Confidential"));
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Context)).RetrieveAsync("bonus policy", topK: 5);

        // The caller's clearance is revoked down to Internal; the next request is
        // built from the new context, as the scope factory would build it.
        retriever.Context = Ctx("Internal");
        var got = await new RetrievalCache(retriever, shared, ScopeFor(retriever.Context))
            .RetrieveAsync("bonus policy", topK: 5);

        Assert.Equal(2, retriever.Calls);
        Assert.DoesNotContain(got, r => r.Chunk.Metadata.ConfidentialityLevel == "Confidential");
    }

    [Fact]
    public async Task A_new_acl_policy_version_forces_a_miss()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Internal", policyVersion: "acl:aaaaaaaaaaaaaaaa"));
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Context)).RetrieveAsync("q", topK: 5);

        retriever.Context = retriever.Context with { AclPolicyVersion = "acl:bbbbbbbbbbbbbbbb" };
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Context)).RetrieveAsync("q", topK: 5);

        Assert.Equal(2, retriever.Calls);
    }

    [Fact]
    public async Task The_order_of_the_groups_does_not_change_the_partition()
    {
        var shared = NewCache();
        var first = Ctx("Internal", groups: ["finance", "hr"]);
        var second = Ctx("Internal", groups: ["hr", "finance"]) with { SubjectId = "someone-else" };
        var retriever = new ContextScopedRetriever(first);
        await new RetrievalCache(retriever, shared, ScopeFor(first)).RetrieveAsync("q", topK: 5);
        retriever.Context = second;
        await new RetrievalCache(retriever, shared, ScopeFor(second)).RetrieveAsync("q", topK: 5);

        Assert.Equal(ScopeFor(first).PartitionKey, ScopeFor(second).PartitionKey);
        Assert.Equal(1, retriever.Calls);
    }

    [Fact]
    public async Task Cache_key_names_never_contain_the_raw_question_text()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var scope = ScopeFor(Ctx("Internal"));
        var retrieval = new RetrievalCache(new ContextScopedRetriever(Ctx("Internal")), recording, scope);
        var response = new ResponseCache(new ContextScopedPipeline(Ctx("Internal")), recording, scope, Identity);

        await retrieval.RetrieveAsync("What is Jane Doe's salary?", topK: 5);
        await response.AskAsync("What is Jane Doe's salary?");

        Assert.NotEmpty(recording.Keys);
        Assert.All(recording.Keys, k => Assert.DoesNotContain("jane", k, StringComparison.OrdinalIgnoreCase));
        Assert.All(recording.Keys, k => Assert.DoesNotContain("salary", k, StringComparison.OrdinalIgnoreCase));
        Assert.All(recording.Keys, k => Assert.DoesNotContain("tenant-a", k, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cache_key_names_are_versioned()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var scope = ScopeFor(Ctx("Internal"));
        await new RetrievalCache(new ContextScopedRetriever(Ctx("Internal")), recording, scope)
            .RetrieveAsync("q", topK: 5);
        await new ResponseCache(new ContextScopedPipeline(Ctx("Internal")), recording, scope, Identity)
            .AskAsync("q");

        Assert.Contains(recording.Keys, k => k.StartsWith("retr:v2:", StringComparison.Ordinal));
        Assert.Contains(recording.Keys, k => k.StartsWith("resp:v2:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unknown_scope_bypasses_both_caches_and_writes_nothing()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var retriever = new ContextScopedRetriever(Ctx("Internal"));
        var pipeline = new ContextScopedPipeline(Ctx("Internal"));
        var unknown = ScopeFor(context: null);
        Assert.Null(unknown.PartitionKey);
        Assert.Null(unknown.Context);

        var retrieval = new RetrievalCache(retriever, recording, unknown);
        var response = new ResponseCache(pipeline, recording, unknown, Identity);
        await retrieval.RetrieveAsync("bonus policy", topK: 5);
        await retrieval.RetrieveAsync("bonus policy", topK: 5);
        await response.AskAsync("bonus policy");
        await response.AskAsync("bonus policy");

        Assert.Empty(recording.Keys);
        Assert.Equal(2, retriever.Calls);
        Assert.Equal(2, pipeline.AskCalls);
    }

    [Fact]
    public async Task A_new_index_generation_forces_a_miss()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Internal"));
        await new RetrievalCache(retriever, shared, ScopeFor(Ctx("Internal", generation: "g-1"))).RetrieveAsync("q", topK: 5);
        await new RetrievalCache(retriever, shared, ScopeFor(Ctx("Internal", generation: "g-1"))).RetrieveAsync("q", topK: 5);
        await new RetrievalCache(retriever, shared, ScopeFor(Ctx("Internal", generation: "g-2"))).RetrieveAsync("q", topK: 5);

        Assert.Equal(2, retriever.Calls);
    }

    [Fact]
    public async Task A_generation_bump_makes_every_layer_miss()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Internal"));
        var pipeline = new ContextScopedPipeline(Ctx("Internal"));
        using var memory = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
        var g1 = ScopeFor(Ctx("Internal", generation: "g-1"));
        var g2 = ScopeFor(Ctx("Internal", generation: "g-2"));

        await new RetrievalCache(retriever, shared, g1).RetrieveAsync("q", topK: 5);
        await new ResponseCache(pipeline, shared, g1, Identity).AskAsync("q");
        new QueryCache(memory, g1).Set("q", new RagResponse("a", [], 1, "s"));

        await new RetrievalCache(retriever, shared, g2).RetrieveAsync("q", topK: 5);
        await new ResponseCache(pipeline, shared, g2, Identity).AskAsync("q");

        Assert.Equal(2, retriever.Calls);
        Assert.Equal(2, pipeline.AskCalls);
        Assert.False(new QueryCache(memory, g2).TryGet("q", out _));
        Assert.True(new QueryCache(memory, g1).TryGet("q", out _));
    }

    [Fact]
    public async Task Request_subject_and_physical_index_do_not_split_the_partition()
    {
        var shared = NewCache();
        var first = Ctx("Internal");
        var second = first with { RequestId = "other-request", SubjectId = "bob", PhysicalIndexName = "elsewhere" };
        var retriever = new ContextScopedRetriever(first);

        await new RetrievalCache(retriever, shared, ScopeFor(first)).RetrieveAsync("q", topK: 5);
        await new RetrievalCache(retriever, shared, ScopeFor(second)).RetrieveAsync("q", topK: 5);

        Assert.Equal(1, retriever.Calls);
    }

    [Fact]
    public async Task A_new_prompt_template_or_model_forces_a_response_miss()
    {
        var shared = NewCache();
        var pipeline = new ContextScopedPipeline(Ctx("Internal"));
        var scope = ScopeFor(pipeline.Context);

        await new ResponseCache(pipeline, shared, scope, Identity).AskAsync("q");
        await new ResponseCache(pipeline, shared, scope, Identity).AskAsync("q");
        await new ResponseCache(pipeline, shared, scope, Identity with { PromptTemplateVersion = "prompt-v2" }).AskAsync("q");
        await new ResponseCache(pipeline, shared, scope, Identity with { ModelId = "other-model" }).AskAsync("q");

        Assert.Equal(3, pipeline.AskCalls);
    }

    [Fact]
    public async Task Same_clearance_but_different_office_or_silo_does_not_share()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Internal"));

        Task Ask(RetrievalContext caller)
        {
            retriever.Context = caller;
            return new RetrievalCache(retriever, shared, ScopeFor(caller)).RetrieveAsync("q", 5);
        }

        await Ask(Ctx("Internal", office: "Paris"));
        await Ask(Ctx("Internal", office: "Lyon"));
        await Ask(Ctx("Internal", silo: "hr"));
        await Ask(Ctx("Internal", office: "Paris")); // repeat: hit

        Assert.Equal(3, retriever.Calls);
    }

    [Fact]
    public void Clearance_is_compared_ordinally_like_SecurityContext()
    {
        // SecurityContext treats "confidential" as an unknown level (Public), so it
        // must not share a partition with "Confidential".
        var upper = ScopeFor(Ctx("Confidential")).PartitionKey;
        var lower = ScopeFor(Ctx("confidential")).PartitionKey;

        Assert.NotNull(upper);
        Assert.NotEqual(upper, lower);
    }

    [Fact]
    public void The_scope_permits_only_what_the_context_permits()
    {
        var scope = ScopeFor(Ctx("Internal", tenant: "tenant-a"));

        Assert.True(scope.Permits(Corpus[0].Chunk.Metadata));    // tenant-a, Internal
        Assert.False(scope.Permits(Corpus[1].Chunk.Metadata));   // tenant-a, Confidential
        Assert.False(scope.Permits(Corpus[2].Chunk.Metadata));   // tenant-b
        Assert.False(ScopeFor(context: null).Permits(Corpus[0].Chunk.Metadata));
    }

    [Fact]
    public async Task A_hit_the_caller_may_not_fully_see_is_treated_as_a_miss()
    {
        var shared = NewCache();
        var retriever = new ContextScopedRetriever(Ctx("Confidential"));
        var scope = new FixedPartitionScope("p1") { Allow = true };
        await new RetrievalCache(retriever, shared, scope).RetrieveAsync("bonus policy", 5);

        // Same partition (a stale or mis-derived scope), but re-authorization rejects the cached sources.
        scope.Allow = false;
        await new RetrievalCache(retriever, shared, scope).RetrieveAsync("bonus policy", 5);

        Assert.Equal(2, retriever.Calls);
    }

    [Fact]
    public async Task A_full_dependency_index_means_the_entry_is_not_cached()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var tracker = new CachedDependencyTracker(maxTrackedEntries: 1);
        Assert.True(tracker.RegisterEntry("someone-else", ["doc-9#0"]));

        var retriever = new ContextScopedRetriever(Ctx("Internal"));
        var cache = new RetrievalCache(retriever, recording, ScopeFor(retriever.Context), dependencies: tracker);
        await cache.RetrieveAsync("q", 5);
        await cache.RetrieveAsync("q", 5);

        Assert.Equal(2, retriever.Calls);
        Assert.Equal(1, tracker.TrackedEntryCount);
    }

    /// <summary>A fixed accessor: the context one request would carry.</summary>
    internal sealed class FixedAccessor(RetrievalContext? context) : IRetrievalContextAccessor
    {
        public RetrievalContext? Current => context;
    }

    /// <summary>A scope with a fixed partition and a switchable re-authorization answer.</summary>
    private sealed class FixedPartitionScope(string partition) : ICacheScope
    {
        public bool Allow { get; set; }
        public string? PartitionKey => partition;
        public RetrievalContext? Context => null;
        public bool Permits(DocumentMetadata metadata) => Allow;
    }

    /// <summary>An <see cref="IRetriever"/> whose results depend on the caller's <see cref="RetrievalContext"/>, like the authorized store.</summary>
    private sealed class ContextScopedRetriever(RetrievalContext context) : IRetriever
    {
        public RetrievalContext Context { get; set; } = context;
        public int Calls { get; private set; }
        public string Strategy => "scoped";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<RetrievalResult>>(
                [.. Corpus.Where(r => Context.Permits(r.Chunk.Metadata)).Take(topK)]);
        }
    }

    /// <summary>An <see cref="IRagPipeline"/> whose answer quotes only what the caller may see.</summary>
    private sealed class ContextScopedPipeline(RetrievalContext context) : IRagPipeline
    {
        private readonly ContextScopedRetriever _retriever = new(context);
        public RetrievalContext Context => _retriever.Context;
        public int AskCalls { get; private set; }

        public async Task<RagResponse> AskAsync(string question, CancellationToken ct = default)
        {
            AskCalls++;
            var sources = await _retriever.RetrieveAsync(question, 5, ct);
            return new RagResponse(string.Join(" | ", sources.Select(s => s.Chunk.Text)), sources, 5, "scoped");
        }

        public async IAsyncEnumerable<RagStreamEvent> AskStreamingAsync(
            string question,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var response = await AskAsync(question, ct);
            yield return new RagStreamEvent(RagStreamEventKind.Sources, Sources: response.Sources);
            yield return new RagStreamEvent(RagStreamEventKind.Token, Token: response.Answer);
            yield return new RagStreamEvent(RagStreamEventKind.Done);
        }
    }
}

/// <summary>An <see cref="IDistributedCache"/> decorator that records every key it is asked about.</summary>
internal sealed class RecordingDistributedCache : IDistributedCache
{
    private readonly IDistributedCache _inner;
    public RecordingDistributedCache(IDistributedCache inner) => _inner = inner;
    public List<string> Keys { get; } = [];
    public List<string> SetKeys { get; } = [];
    public List<string> RemovedKeys { get; } = [];

    public byte[]? Get(string key) { Keys.Add(key); return _inner.Get(key); }
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) { Keys.Add(key); return _inner.GetAsync(key, token); }
    public void Refresh(string key) { Keys.Add(key); _inner.Refresh(key); }
    public Task RefreshAsync(string key, CancellationToken token = default) { Keys.Add(key); return _inner.RefreshAsync(key, token); }
    public void Remove(string key) { Keys.Add(key); RemovedKeys.Add(key); _inner.Remove(key); }
    public Task RemoveAsync(string key, CancellationToken token = default) { Keys.Add(key); RemovedKeys.Add(key); return _inner.RemoveAsync(key, token); }
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { Keys.Add(key); SetKeys.Add(key); _inner.Set(key, value, options); }
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Keys.Add(key);
        SetKeys.Add(key);
        return _inner.SetAsync(key, value, options, token);
    }
}
