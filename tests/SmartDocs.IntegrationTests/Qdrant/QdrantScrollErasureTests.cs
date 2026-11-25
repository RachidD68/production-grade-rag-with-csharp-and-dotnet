using Qdrant.Client;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Operations.Compliance;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Qdrant;

/// <summary>
/// <see cref="QdrantVectorStore.ScrollAsync"/> against a live Qdrant: a filtered scroll
/// crosses Qdrant's page boundary and returns every matching point, so a partial
/// erasure finds and removes the subject's row that a search page of other rows hides.
/// Gated behind <c>RUN_QDRANT_INTEGRATION=1</c>; <c>QDRANT_ENDPOINT</c> (default
/// <c>localhost:6334</c>) names the gRPC endpoint.
/// </summary>
[Trait("Category", "RealQdrant")]
public sealed class QdrantScrollErasureTests
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    private const string Subject = "subject-4711";
    private static readonly float[] Probe = [1f, 0f, 0f];

    private static string Endpoint => Environment.GetEnvironmentVariable("QDRANT_ENDPOINT") is { Length: > 0 } e ? e : "localhost:6334";

    [RequiresEnvFact(GateVar, "start a local Qdrant (gRPC on localhost:6334, or set QDRANT_ENDPOINT=host:port)")]
    public async Task A_partial_erasure_reaches_the_subjects_row_beyond_a_full_probe_page()
    {
        var parts = Endpoint.Split(':', 2);
        using var client = new QdrantClient(parts[0], parts.Length == 2 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 6334);
        var collection = $"smartdocs-itest-scroll-{Guid.NewGuid():N}";
        var store = new QdrantVectorStore(client, collection, vectorSize: 3);
        try
        {
            await store.EnsureCollectionExistsAsync();
            // 300 rows of a shared document (more than one 256-point scroll page), all ranked
            // above the subject's one listed chunk.
            var rows = Enumerable.Range(0, 300).Select(i => Row(i, "Remote work is allowed two days a week.", [1f, 0f, 0f])).ToList();
            rows.Add(Row(300, "Employee 4711 asked for a standing desk.", [0.5f, 0.5f, 0f]));
            await store.UpsertAsync(rows);

            var scrolled = new List<DocumentChunk>();
            await foreach (var chunk in store.ScrollAsync(MetadataFilter.Where(m => m.Id == "doc-5")))
            {
                scrolled.Add(chunk);
            }
            Assert.Equal(301, scrolled.Count);

            var inventory = new InMemorySubjectDataInventory();
            inventory.SetTenant(Subject, "tenant-a");
            inventory.AddChunk(Subject, "doc-5#300", "doc-5");
            var erasure = new VectorStoreErasureStore(store, inventory, Probe, pageSize: 50);

            Assert.Equal(1, await erasure.CountRemainingAsync(Subject));
            Assert.Equal(1, await erasure.EraseAsync(Subject));
            Assert.Equal(0, await erasure.CountRemainingAsync(Subject));
            Assert.Equal(300ul, await client.CountAsync(collection, exact: true));
        }
        finally
        {
            try { await client.DeleteCollectionAsync(collection); } catch { /* best-effort cleanup */ }
        }
    }

    private static EmbeddedChunk Row(int index, string text, float[] vector)
    {
        var metadata = new DocumentMetadata("doc-5", "hr-policies", "HR", "Paris", "Internal", "Policy", 2026, "author",
            new DateOnly(2026, 1, 1), "Shared document")
        {
            TenantId = "tenant-a",
            DocumentVersion = "v1",
        };
        return new EmbeddedChunk(new DocumentChunk($"doc-5#{index}", "doc-5", index, text, 0, text.Length, metadata), vector, "test-model");
    }
}
