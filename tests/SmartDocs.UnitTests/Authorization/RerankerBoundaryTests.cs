using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;
using SmartDocs.Reranking.Authorization;
using static SmartDocs.UnitTests.Authorization.AuthorizationWorld;

namespace SmartDocs.UnitTests.Authorization;

/// <summary>
/// Boundary <see cref="DisclosureBoundary.ExternalReranker"/>: candidate text leaves the
/// process only after the guard has run. These are the Edition2.Labs
/// <c>Authorization.Filter</c> + <c>RecordingBoundary</c> cases.
/// </summary>
public sealed class RerankerBoundaryTests
{
    [Fact]
    public async Task Forbidden_evidence_never_reaches_the_external_reranker()
    {
        // Labs fixture: (tenant-a, doc-1, reader) allowed; (tenant-b, doc-1, reader) other tenant; (tenant-a, doc-2, finance) restricted.
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice", "Internal", "reader");
        var allowed = await world.PublishAsync("tenant-a", "doc-1", "allowed", Axis(0), group: "reader");
        var otherTenant = await world.PublishAsync("tenant-b", "doc-1", "other tenant", Axis(0), group: "reader");
        var restricted = await world.PublishAsync("tenant-a", "doc-2", "restricted", Axis(0), group: "finance");
        var outbound = new RecordingExternalReranker();
        var reranker = new AuthorizingReranker(outbound, world.Accessor, world.Guard);

        IReadOnlyList<RetrievalResult> reranked;
        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            reranked = await reranker.RerankAsync("What does the policy say?", [Hit(allowed), Hit(otherTenant), Hit(restricted)], 3);
        }

        Assert.Equal("allowed", Assert.Single(outbound.Last).Chunk.Text);
        Assert.Equal("allowed", Assert.Single(reranked).Chunk.Text);
        Assert.Equal(outbound.Implementation, reranker.Implementation);
    }

    [Fact]
    public async Task Another_tenants_chunk_with_an_identical_document_id_is_denied_before_the_external_hop()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "same policy", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "same policy", Axis(0));
        Assert.Equal(mine.ChunkId, theirs.ChunkId);
        Assert.Equal(mine.Metadata.DocumentVersion is null, theirs.Metadata.DocumentVersion is null);
        Assert.NotEqual(mine.StorageKey, theirs.StorageKey);
        var outbound = new RecordingExternalReranker();
        var reranker = new AuthorizingReranker(outbound, world.Accessor, world.Guard);

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            await reranker.RerankAsync("q", [Hit(theirs), Hit(mine)], 2);
        }

        var sent = Assert.Single(outbound.Last);
        Assert.Equal(mine.StorageKey, sent.Chunk.StorageKey);
        Assert.Equal("tenant-leak-prevented", Assert.Single(world.Alerts.Incidents).Kind);
    }

    [Fact]
    public async Task External_rerank_without_a_context_is_refused_and_nothing_is_sent()
    {
        var world = new AuthorizationWorld();
        var chunk = await world.PublishAsync("tenant-a", "doc-1", "text", Axis(0));
        var outbound = new RecordingExternalReranker();
        var reranker = new AuthorizingReranker(outbound, world.Accessor, world.Guard);

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => reranker.RerankAsync("q", [Hit(chunk)], 1));

        Assert.Equal(DisclosureBoundary.ExternalReranker, ex.Boundary);
        Assert.Null(outbound.LastOrNull);
    }

    [Fact]
    public async Task RerankingMiddleware_wraps_an_external_reranker_with_the_guard()
    {
        var world = new AuthorizationWorld();
        var ctx = world.Grant("tenant-a", "alice");
        var mine = await world.PublishAsync("tenant-a", "doc-1", "mine", Axis(0));
        var theirs = await world.PublishAsync("tenant-b", "doc-1", "theirs", Axis(0));
        var outbound = new RecordingExternalReranker();
        var middleware = new RerankingMiddleware(new FixedRetriever(Hit(theirs), Hit(mine)), outbound,
            candidateCount: 5, accessor: world.Accessor, guard: world.Guard);

        using (AmbientRetrievalContextAccessor.Begin(ctx))
        {
            var hits = await middleware.RetrieveAsync("q", 2);
            Assert.Equal("mine", Assert.Single(hits).Chunk.Text);
        }

        Assert.Equal("mine", Assert.Single(outbound.Last).Chunk.Text);
    }

    [Fact]
    public async Task An_in_process_reranker_receives_the_already_authorized_list_without_a_guard_call()
    {
        var world = new AuthorizationWorld();
        var a = await world.PublishAsync("tenant-a", "doc-1", "one", Axis(0));
        var b = await world.PublishAsync("tenant-a", "doc-2", "two", Axis(0));
        var inProcess = new RecordingInProcessReranker();
        var guard = new CountingGuard();
        var middleware = new RerankingMiddleware(new FixedRetriever(Hit(a), Hit(b)), inProcess,
            candidateCount: 5, accessor: world.Accessor, guard: guard);

        // No ambient context: an in-process hop does not need one.
        var hits = await middleware.RetrieveAsync("q", 2);

        Assert.Equal(2, hits.Count);
        Assert.Equal(2, inProcess.Last.Count);
        Assert.Equal(0, guard.Calls);
    }

    [Fact]
    public void Cohere_and_LlmRerank_are_external_and_the_in_process_rerankers_are_not()
    {
        Assert.True(typeof(IExternalReranker).IsAssignableFrom(typeof(CohereReranker)));
        Assert.True(typeof(IExternalReranker).IsAssignableFrom(typeof(LlmRerank)));
        Assert.False(typeof(IExternalReranker).IsAssignableFrom(typeof(NoOpReranker)));
        Assert.False(typeof(IExternalReranker).IsAssignableFrom(typeof(OnnxCrossEncoderReranker)));
        Assert.False(typeof(IExternalReranker).IsAssignableFrom(typeof(AuthorizingReranker)));
    }

    internal sealed class RecordingExternalReranker : IExternalReranker
    {
        public IReadOnlyList<RetrievalResult>? LastOrNull { get; private set; }

        public IReadOnlyList<RetrievalResult> Last => LastOrNull ?? [];

        public string Implementation => "recording-hosted";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
        {
            LastOrNull = [.. candidates];
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
        }
    }

    private sealed class RecordingInProcessReranker : IReranker
    {
        public IReadOnlyList<RetrievalResult> Last { get; private set; } = [];

        public string Implementation => "recording-onnx";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default)
        {
            Last = [.. candidates];
            return Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
        }
    }

    private sealed class CountingGuard : IDisclosureGuard
    {
        public int Calls { get; private set; }

        public ValueTask<DisclosureResult> AuthorizeAsync(
            DisclosureBoundary boundary, RetrievalContext context, IReadOnlyList<RetrievalResult> candidates, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new DisclosureResult(candidates, [], context, false));
        }
    }

    private sealed class FixedRetriever(params RetrievalResult[] rows) : IRetriever
    {
        public string Strategy => "fixed";

        public Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(string query, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([.. rows.Take(topK)]);
    }
}
