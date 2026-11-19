using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Generation;
using SmartDocs.Performance;
using SmartDocs.Performance.Caching;
using SmartDocs.Routing.Filtering;

namespace SmartDocs.UnitTests.Performance;

/// <summary>
/// F07: the response and retrieval caches must never serve one caller's entry
/// to a caller with a different access scope.
/// </summary>
public sealed class CacheScopeIsolationTests
{
    private static readonly ResponseCacheIdentity Identity = new("prompt-v1", "test-model");

    private static SecurityContextCacheScope ScopeFor(SecurityContext security, string generation = StaticIndexGeneration.DefaultGeneration) =>
        new(security, new StaticIndexGeneration(generation));

    private static MemoryDistributedCache NewCache() =>
        new(Options.Create(new MemoryDistributedCacheOptions()));

    private static DocumentChunk Chunk(string docId, string level, string text)
    {
        var meta = new DocumentMetadata(docId, "x", "x", "x", level, "Policy",
            2026, "x", new DateOnly(2026, 1, 1), "x");
        return new DocumentChunk(docId + "#0", docId, 0, text, 0, text.Length, meta);
    }

    private static readonly RetrievalResult[] Corpus =
    [
        new(Chunk("hr-001", "Internal", "Bonus policy overview"), 0.9),
        new(Chunk("fin-009", "Confidential", "Executive bonus pool"), 0.8),
    ];

    [Fact]
    public async Task RetrievalCache_two_clearances_asking_the_same_question_never_share_an_entry()
    {
        var shared = NewCache();
        var confidential = new SecurityScopedRetriever(new SecurityContext("Confidential"));
        var internalOnly = new SecurityScopedRetriever(new SecurityContext("Internal"));
        var confidentialCache = new RetrievalCache(confidential, shared, ScopeFor(confidential.Security));
        var internalCache = new RetrievalCache(internalOnly, shared, ScopeFor(internalOnly.Security));

        await confidentialCache.RetrieveAsync("bonus policy", topK: 5);
        var got = await internalCache.RetrieveAsync("Bonus policy ", topK: 5);

        Assert.DoesNotContain(got, r => r.Chunk.Metadata.ConfidentialityLevel == "Confidential");
        Assert.Equal(1, internalOnly.Calls);
    }

    [Fact]
    public async Task ResponseCache_two_clearances_asking_the_same_question_never_share_an_entry()
    {
        var shared = NewCache();
        var confidential = new SecurityScopedPipeline(new SecurityContext("Confidential"));
        var internalOnly = new SecurityScopedPipeline(new SecurityContext("Internal"));
        var confidentialCache = new ResponseCache(confidential, shared, ScopeFor(confidential.Security), Identity);
        var internalCache = new ResponseCache(internalOnly, shared, ScopeFor(internalOnly.Security), Identity);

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
        var retriever = new SecurityScopedRetriever(new SecurityContext("Confidential"));
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Security)).RetrieveAsync("bonus policy", topK: 5);

        // The caller's clearance is revoked down to Internal; the next request is
        // built from the new context, as a scoped registration would build it.
        retriever.Security = new SecurityContext("Internal");
        var got = await new RetrievalCache(retriever, shared, ScopeFor(retriever.Security))
            .RetrieveAsync("bonus policy", topK: 5);

        Assert.Equal(2, retriever.Calls);
        Assert.DoesNotContain(got, r => r.Chunk.Metadata.ConfidentialityLevel == "Confidential");
    }

    [Fact]
    public async Task Cache_key_names_never_contain_the_raw_question_text()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var scope = ScopeFor(new SecurityContext("Internal"));
        var retrieval = new RetrievalCache(new SecurityScopedRetriever(new SecurityContext("Internal")), recording, scope);
        var response = new ResponseCache(new SecurityScopedPipeline(new SecurityContext("Internal")), recording, scope, Identity);

        await retrieval.RetrieveAsync("What is Jane Doe's salary?", topK: 5);
        await response.AskAsync("What is Jane Doe's salary?");

        Assert.NotEmpty(recording.Keys);
        Assert.All(recording.Keys, k => Assert.DoesNotContain("jane", k, StringComparison.OrdinalIgnoreCase));
        Assert.All(recording.Keys, k => Assert.DoesNotContain("salary", k, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Cache_key_names_are_versioned()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var scope = ScopeFor(new SecurityContext("Internal"));
        await new RetrievalCache(new SecurityScopedRetriever(new SecurityContext("Internal")), recording, scope)
            .RetrieveAsync("q", topK: 5);
        await new ResponseCache(new SecurityScopedPipeline(new SecurityContext("Internal")), recording, scope, Identity)
            .AskAsync("q");

        Assert.Contains(recording.Keys, k => k.StartsWith("retr:v2:", StringComparison.Ordinal));
        Assert.Contains(recording.Keys, k => k.StartsWith("resp:v2:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unknown_scope_bypasses_both_caches_and_writes_nothing()
    {
        var recording = new RecordingDistributedCache(NewCache());
        var retriever = new SecurityScopedRetriever(new SecurityContext("Internal"));
        var pipeline = new SecurityScopedPipeline(new SecurityContext("Internal"));
        var unknown = new SecurityContextCacheScope(security: null);
        Assert.Null(unknown.PartitionKey);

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
        var retriever = new SecurityScopedRetriever(new SecurityContext("Internal"));
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Security, "gen-1")).RetrieveAsync("q", topK: 5);
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Security, "gen-1")).RetrieveAsync("q", topK: 5);
        await new RetrievalCache(retriever, shared, ScopeFor(retriever.Security, "gen-2")).RetrieveAsync("q", topK: 5);

        Assert.Equal(2, retriever.Calls);
    }

    [Fact]
    public async Task A_new_prompt_template_or_model_forces_a_response_miss()
    {
        var shared = NewCache();
        var pipeline = new SecurityScopedPipeline(new SecurityContext("Internal"));
        var scope = ScopeFor(pipeline.Security);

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
        var retriever = new SecurityScopedRetriever(new SecurityContext("Internal"));

        Task Ask(SecurityContext caller)
        {
            retriever.Security = caller;
            return new RetrievalCache(retriever, shared, ScopeFor(caller)).RetrieveAsync("q", 5);
        }

        await Ask(new SecurityContext("Internal", Office: "Paris"));
        await Ask(new SecurityContext("Internal", Office: "Lyon"));
        await Ask(new SecurityContext("Internal", Silo: "hr"));
        await Ask(new SecurityContext("Internal", Office: "Paris")); // repeat: hit

        Assert.Equal(3, retriever.Calls);
    }

    [Fact]
    public void Clearance_is_compared_ordinally_like_SecurityContext()
    {
        // SecurityContext treats "confidential" as an unknown level (Public), so it
        // must not share a partition with "Confidential".
        var upper = ScopeFor(new SecurityContext("Confidential")).PartitionKey;
        var lower = ScopeFor(new SecurityContext("confidential")).PartitionKey;

        Assert.NotNull(upper);
        Assert.NotEqual(upper, lower);
    }

    [Fact]
    public async Task A_hit_the_caller_may_not_fully_see_is_treated_as_a_miss()
    {
        var shared = NewCache();
        var retriever = new SecurityScopedRetriever(new SecurityContext("Confidential"));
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

        var retriever = new SecurityScopedRetriever(new SecurityContext("Internal"));
        var cache = new RetrievalCache(retriever, recording, ScopeFor(retriever.Security), dependencies: tracker);
        await cache.RetrieveAsync("q", 5);
        await cache.RetrieveAsync("q", 5);

        Assert.Equal(2, retriever.Calls);
        Assert.Equal(1, tracker.TrackedEntryCount);
    }

    /// <summary>A scope with a fixed partition and a switchable re-authorization answer.</summary>
    private sealed class FixedPartitionScope(string partition) : ICacheScope
    {
        public bool Allow { get; set; }
        public string? PartitionKey => partition;
        public bool Permits(DocumentMetadata metadata) => Allow;
    }

    /// <summary>An <see cref="IRetriever"/> whose results depend on the caller's <see cref="SecurityContext"/>, like SelfQueryRetriever.</summary>
    private sealed class SecurityScopedRetriever : IRetriever
    {
        public SecurityScopedRetriever(SecurityContext security) => Security = security;
        public SecurityContext Security { get; set; }
        public int Calls { get; private set; }
        public string Strategy => "scoped";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string q, int topK, CancellationToken ct = default)
        {
            Calls++;
            var filter = Security.ToFilter();
            return Task.FromResult<IReadOnlyList<RetrievalResult>>(
                [.. Corpus.Where(r => filter.Matches(r.Chunk.Metadata)).Take(topK)]);
        }
    }

    /// <summary>An <see cref="IRagPipeline"/> whose answer quotes only what the caller may see.</summary>
    private sealed class SecurityScopedPipeline : IRagPipeline
    {
        private readonly SecurityScopedRetriever _retriever;
        public SecurityScopedPipeline(SecurityContext security) => _retriever = new SecurityScopedRetriever(security);
        public SecurityContext Security => _retriever.Security;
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

    public byte[]? Get(string key) { Keys.Add(key); return _inner.Get(key); }
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) { Keys.Add(key); return _inner.GetAsync(key, token); }
    public void Refresh(string key) { Keys.Add(key); _inner.Refresh(key); }
    public Task RefreshAsync(string key, CancellationToken token = default) { Keys.Add(key); return _inner.RefreshAsync(key, token); }
    public void Remove(string key) { Keys.Add(key); _inner.Remove(key); }
    public Task RemoveAsync(string key, CancellationToken token = default) { Keys.Add(key); return _inner.RemoveAsync(key, token); }
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { Keys.Add(key); _inner.Set(key, value, options); }
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Keys.Add(key);
        return _inner.SetAsync(key, value, options, token);
    }
}
