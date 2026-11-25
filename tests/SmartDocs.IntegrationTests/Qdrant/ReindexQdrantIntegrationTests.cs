using Microsoft.Extensions.Logging.Abstractions;
using Qdrant.Client;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.IntegrationTests.Qdrant;

/// <summary>
/// The reindex command line end to end against a live Qdrant: <see cref="ReindexCli"/> over
/// <see cref="ReindexCommands"/>, the durable <see cref="ReindexState"/> and the backend
/// <see cref="ReindexBackend"/> selects for <c>--qdrant</c>
/// (<see cref="QdrantGenerationIndexProvisioner"/>, <see cref="QdrantAliasGenerationPointer"/>).
/// Gated behind <c>RUN_QDRANT_INTEGRATION=1</c>; <c>QDRANT_ENDPOINT</c> (<c>host:port</c>,
/// default <c>localhost:6334</c>) names the gRPC endpoint.
/// </summary>
[Trait("Category", "RealQdrant")]
public sealed class ReindexQdrantIntegrationTests
{
    private const string GateVar = "RUN_QDRANT_INTEGRATION";
    private const string HowToRun = "start a local Qdrant (gRPC on localhost:6334, or set QDRANT_ENDPOINT=host:port)";

    private static string Endpoint => Environment.GetEnvironmentVariable("QDRANT_ENDPOINT") is { Length: > 0 } endpoint ? endpoint : "localhost:6334";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Discover_build_validate_and_publish_write_a_generation_and_move_the_qdrant_alias()
    {
        var alias = $"smartdocs-itest-{Guid.NewGuid():N}";
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "smartdocs-reindex-itest", Guid.NewGuid().ToString("N"))).FullName;
        var source = Directory.CreateDirectory(Path.Combine(root, "hr-policies")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "vacation.md"), string.Concat(Enumerable.Repeat("Employees accrue twenty paid vacation days per fiscal year. ", 12)));
        await File.WriteAllTextAsync(Path.Combine(source, "remote.txt"), "Remote work is allowed up to three days per week with approval.");
        await File.WriteAllTextAsync(Path.Combine(source, "parental.md"), "Parental leave provides eighteen weeks of fully paid time off.");
        Assert.True(ReindexHostOptions.TrySplit(["status", "--qdrant", Endpoint, "--alias", alias, "--state", Path.Combine(root, "state")], out _, out var host, out var error), error);

        var parts = Endpoint.Split(':', 2);
        using var admin = new QdrantClient(parts[0], parts.Length == 2 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 6334);
        string? generationId = null;
        try
        {
            await using (var state = await ReindexState.OpenAsync(host.State!, host.Alias))
            using (var backend = ReindexBackend.Select(host, state.Layout, new ReindexClients(
                (h, p) => new QdrantClient(h, p),
                _ => throw new InvalidOperationException("Azure AI Search is not part of this test."))))
            {
                var lifecycle = new IndexGenerationLifecycle(state.Generations, backend.ActivePointer, backend.Provisioner, state.Erasures, state.Documents);
                var commands = new ReindexCommands(lifecycle, state.Generations, backend.ActivePointer, backend.Provisioner, state.Documents,
                    ReindexEmbedders.For(host, _ => null));

                async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
                {
                    using var output = new StringWriter();
                    using var errors = new StringWriter();
                    var exit = await ReindexCli.RunAsync(args, commands, output, errors,
                        path => (chunker, parsers) => ReindexSources.FromDirectory(path, host.Tenant, chunker, parsers),
                        backend.IndexFormat);
                    return (exit, output.ToString(), errors.ToString());
                }

                var discover = await RunAsync("discover", "--model", "bag-of-words-256", "--dimensions", "256", "--chunker", "recursive-400",
                    "--parser", "markdown/1.0", "--reason", "integration test");
                Assert.True(discover.Exit == 0, discover.Err);
                generationId = discover.Out.Split(' ')[1];
                var physical = $"{alias}__{generationId}";

                var build = await RunAsync("build", generationId, "--source", source);
                var validate = await RunAsync("validate", generationId);
                var publish = await RunAsync("publish", generationId);

                // markdown/1.0 reads *.md only: remote.txt is not part of the source.
                Assert.True(build.Exit == 0, build.Out + build.Err);
                Assert.StartsWith($"built {generationId} into {physical}: 2 published, 0 unchanged, 0 rejected, 0 stale, 0 skipped (2 documents)", build.Out, StringComparison.Ordinal);
                Assert.True(validate.Exit == 0, validate.Out + validate.Err);
                Assert.True(publish.Exit == 0, publish.Out + publish.Err);
                Assert.StartsWith($"published {generationId}: pointer -> {physical}", publish.Out, StringComparison.Ordinal);

                var active = await new QdrantAliasGenerationPointer(admin, alias).ReadAsync();
                Assert.Equal(generationId, active?.GenerationId);
                var aliases = await admin.ListCollectionAliasesAsync(physical);
                Assert.Contains(alias, aliases);
                var points = await admin.CountAsync(physical, exact: true);
                Assert.True(points >= 4, $"recursive-400 should split vacation.md: {points} point(s)");

                var published = (await state.Generations.GetAsync(generationId))!;
                Assert.Equal(IndexGenerationState.Published, published.State);
                Assert.Equal(QdrantGenerationIndexProvisioner.HybridIndexFormat, published.Spec.IndexFormatVersion);

                // The collection is the hybrid layout: a named dense vector and the IDF-modified
                // sparse vector, so the Qdrant hybrid retriever can query the pinned generation.
                var info = await admin.GetCollectionInfoAsync(physical);
                Assert.Equal(256ul, info.Config.Params.VectorsConfig.ParamsMap.Map["dense"].Size);
                Assert.Equal(global::Qdrant.Client.Grpc.Modifier.Idf, info.Config.Params.SparseVectorsConfig.Map["sparse"].Modifier);
                var embedder = new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
                    HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
                var hybrid = new QdrantHybridRetriever(admin, embedder, physical);
                var hits = await hybrid.RetrieveAsync("parental leave weeks", topK: 3);
                Assert.Contains(hits, h => h.Chunk.DocumentId.Contains("parental", StringComparison.Ordinal));
            }
        }
        finally
        {
            try { await admin.DeleteAliasAsync(alias); } catch { /* best-effort cleanup */ }
            if (generationId is not null)
            {
                try { await admin.DeleteCollectionAsync($"{alias}__{generationId}"); } catch { /* best-effort cleanup */ }
            }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { /* best-effort cleanup */ }
        }
    }
}
