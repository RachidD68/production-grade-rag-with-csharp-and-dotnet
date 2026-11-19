using System.Collections.Immutable;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Reranking;
using SmartDocs.Reranking.Authorization;

namespace SmartDocs.UnitTests.Reranking;

/// <summary>
/// Evidence travels inside <see cref="RetrievalResult.Chunk"/>: every reranker returns its
/// input chunks, so the row stamps (tenant, access group, document version, generation,
/// locator, provenance) survive <c>RerankAsync</c>.
/// </summary>
public sealed class RerankerStampPreservationTests
{
    public static TheoryData<string> Rerankers => ["no-op", "llm", "cohere", "onnx", "authorizing"];

    [Theory]
    [MemberData(nameof(Rerankers))]
    public async Task Rerankers_return_the_input_chunks_with_their_stamps(string kind)
    {
        RetrievalResult[] candidates = [new(Stamped("doc-1"), 0.2), new(Stamped("doc-2"), 0.1)];
        using var http = new HttpClient(new RerankingRegistrationTests.CapturingHandler());
        IReranker reranker = kind switch
        {
            "no-op" => new NoOpReranker(),
            "llm" => new LlmRerank(new StubChatClient(_ => "0.7")),
            "cohere" => new CohereReranker(http, "test-key-not-a-secret"),
            "onnx" => new OnnxCrossEncoderReranker(new FixedModel()),
            _ => new AuthorizingReranker(new PassThroughExternal(), new AmbientRetrievalContextAccessor(), new MetadataDisclosureGuard()),
        };

        IReadOnlyList<RetrievalResult> output;
        using (AmbientRetrievalContextAccessor.Begin(Context()))
        {
            output = await reranker.RerankAsync("remote work", candidates, 2);
        }

        Assert.Equal(2, output.Count);
        foreach (var result in output)
        {
            var original = candidates.Single(c => c.Chunk.ChunkId == result.Chunk.ChunkId).Chunk;
            Assert.Same(original, result.Chunk);
            Assert.Equal("tenant-a", result.Chunk.Metadata.TenantId);
            Assert.Equal("hr", result.Chunk.Metadata.AccessGroup);
            Assert.Equal("sha-v1", result.Chunk.Metadata.DocumentVersion);
            Assert.Equal("g-1", result.Chunk.Metadata.IndexGeneration);
            Assert.Equal(3, result.Chunk.Locator!.PageNumber);
            Assert.Equal("sig", result.Chunk.Provenance);
            Assert.Equal(original.ToEvidence(), result.ToEvidence());
        }
    }

    private static DocumentChunk Stamped(string documentId)
    {
        var metadata = new DocumentMetadata(documentId, "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "a",
            new DateOnly(2026, 1, 1), "t")
        {
            TenantId = "tenant-a",
            AccessGroup = "hr",
            DocumentVersion = "sha-v1",
            IndexGeneration = "g-1",
        };
        return new DocumentChunk($"{documentId}#0", documentId, 0, "remote work text " + documentId, 0, 20, metadata)
        {
            Provenance = "sig",
            Locator = new EvidenceLocator(0, 20, PageNumber: 3),
        };
    }

    private static RetrievalContext Context()
    {
        var e = new Entitlements(new SecurityContext("Internal"), ImmutableHashSet.Create(StringComparer.Ordinal, "hr"));
        return new RetrievalContext
        {
            TenantId = "tenant-a",
            SubjectId = "alice",
            Security = e.Security,
            Groups = e.Groups,
            AclPolicyVersion = e.PolicyVersion,
            IndexGeneration = "g-1",
            PhysicalIndexName = "smartdocs__g-1",
            RequestId = "req-1",
        };
    }

    private sealed class FixedModel : ICrossEncoderModel
    {
        public string ModelId => "fixed";

        public IReadOnlyList<float> Score(string query, IReadOnlyList<string> documents) =>
            [.. documents.Select((_, i) => 1f - (0.1f * i))];
    }

    private sealed class PassThroughExternal : IExternalReranker
    {
        public string Implementation => "pass-through";

        public Task<IReadOnlyList<RetrievalResult>> RerankAsync(
            string query, IReadOnlyList<RetrievalResult> candidates, int topK, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RetrievalResult>>([.. candidates.Take(topK)]);
    }
}
