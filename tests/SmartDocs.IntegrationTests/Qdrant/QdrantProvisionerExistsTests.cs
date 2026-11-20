using Qdrant.Client;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.IntegrationTests.Qdrant;

/// <summary>
/// <see cref="QdrantGenerationIndexProvisioner.ExistsAsync"/> against a live Qdrant: the
/// answer the GDPR erasure asks before it opens a Failed generation. Gated behind
/// <c>RUN_QDRANT_INTEGRATION=1</c>; <c>QDRANT_ENDPOINT</c> (<c>host:port</c>, default
/// <c>localhost:6334</c>) names the gRPC endpoint.
/// </summary>
[Trait("Category", "RealQdrant")]
public sealed class QdrantProvisionerExistsTests
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    private const string HowToRun = "start a local Qdrant (gRPC on localhost:6334, or set QDRANT_ENDPOINT=host:port)";

    private static string Endpoint => Environment.GetEnvironmentVariable("QDRANT_ENDPOINT") is { Length: > 0 } endpoint ? endpoint : "localhost:6334";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Exists_is_false_before_create_true_after_and_false_after_drop()
    {
        var parts = Endpoint.Split(':', 2);
        using var client = new QdrantClient(parts[0], parts.Length == 2 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 6334);
        var provisioner = new QdrantGenerationIndexProvisioner(client);
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        var generation = new IndexGeneration(
            "g-20261120-001",
            IndexGenerationState.Preparing,
            $"{alias}__g-20261120-001",
            new IndexGenerationSpec(new EmbeddingProfile("test-model", 4, "cosine"), "fixed-512", [], "qdrant/hnsw-m16-ef128/v1"),
            2,
            DateTimeOffset.UnixEpoch,
            []);
        try
        {
            Assert.False(await provisioner.ExistsAsync(generation));

            await provisioner.CreateAsync(generation);
            Assert.True(await provisioner.ExistsAsync(generation));

            await provisioner.DropAsync(generation);
            Assert.False(await provisioner.ExistsAsync(generation));
        }
        finally
        {
            try { await client.DeleteCollectionAsync(generation.PhysicalIndexName); } catch { /* best-effort cleanup */ }
        }
    }
}
