using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Qdrant.Client;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Generations;
using SmartDocs.Core.Offline;
using SmartDocs.Ingestion.Embeddings;
using SmartDocs.Ingestion.Generations;
using SmartDocs.Operations.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.IntegrationTests.Postgres;

/// <summary>
/// The reindex command line end to end against a live PostgreSQL with <c>pgvector</c>:
/// <c>--postgres</c> selects <see cref="PostgresGenerationIndexProvisioner"/> (a table per
/// generation) and the <see cref="PostgresGenerationPointer"/> row, and the published table
/// is the one <see cref="PostgresHybridRetriever"/> reads when a request is pinned to it.
/// Gated behind <c>RUN_POSTGRES_INTEGRATION=1</c> plus <c>POSTGRES_CONNECTION_STRING</c>;
/// the database must allow <c>CREATE EXTENSION vector</c> (or have it already). Each run uses
/// its own alias, so its own pointer row and generation table, and removes both.
/// </summary>
[Trait("Category", "RealPostgres")]
public sealed class PostgresGenerationProvisionerIntegrationTests
{
    private const string GateVar = "RUN_POSTGRES_INTEGRATION";
    private const string HowToRun = "set POSTGRES_CONNECTION_STRING to a PostgreSQL with pgvector you may create tables in";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Discover_build_validate_and_publish_write_a_pgvector_generation_and_move_the_pointer_row()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");

        var alias = $"sd_itest_{Guid.NewGuid():N}"[..20];
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "smartdocs-reindex-pg-itest", Guid.NewGuid().ToString("N"))).FullName;
        var source = Directory.CreateDirectory(Path.Combine(root, "hr-policies")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "vacation.md"), "Employees accrue twenty paid vacation days per fiscal year.");
        await File.WriteAllTextAsync(Path.Combine(source, "parental.md"), "Parental leave provides eighteen weeks of fully paid time off.");
        Assert.True(ReindexHostOptions.TrySplit(["status", "--postgres", "env:POSTGRES_CONNECTION_STRING", "--alias", alias, "--state", Path.Combine(root, "state")],
            out _, out var host, out var error), error);

        await using var admin = NpgsqlDataSource.Create(connectionString!);
        bool pointerTableExisted;
        await using (var exists = admin.CreateCommand($"SELECT to_regclass('\"{PostgresGenerationPointer.DefaultTableName}\"') IS NOT NULL"))
        {
            pointerTableExisted = await exists.ExecuteScalarAsync() is true;
        }
        string? physical = null;
        try
        {
            await using (var state = await ReindexState.OpenAsync(host.State!, host.Alias))
            using (var backend = ReindexBackend.Select(host, state.Layout, new ReindexClients(
                (h, p) => new QdrantClient(h, p),
                _ => throw new InvalidOperationException("Azure AI Search is not part of this test."))))
            {
                await backend.PrepareAsync();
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

                var discover = await RunAsync("discover", "--model", "bag-of-words-256", "--dimensions", "256", "--parser", "markdown/1.0", "--reason", "integration test");
                Assert.True(discover.Exit == 0, discover.Err);
                var generationId = discover.Out.Split(' ')[1];
                physical = $"{alias}__{generationId}";

                var build = await RunAsync("build", generationId, "--source", source);
                Assert.True(build.Exit == 0, build.Out + build.Err);
                var validate = await RunAsync("validate", generationId);
                Assert.True(validate.Exit == 0, validate.Out + validate.Err);
                var publish = await RunAsync("publish", generationId);
                Assert.True(publish.Exit == 0, publish.Out + publish.Err);

                var active = await backend.ActivePointer.ReadAsync();
                Assert.Equal((generationId, physical), (active?.GenerationId, active?.PhysicalIndexName));
                var published = (await state.Generations.GetAsync(generationId))!;
                Assert.Equal(PostgresGenerationIndexProvisioner.IndexFormat, published.Spec.IndexFormatVersion);
                Assert.True(await backend.Provisioner.ExistsAsync(published));

                // The table is the one the hybrid retriever reads on a pinned request.
                var embedder = new EmbeddingService(new HashingEmbeddingGenerator(), HashingEmbeddingGenerator.ModelId,
                    HashingEmbeddingGenerator.Dimensions, NullLogger<EmbeddingService>.Instance);
                await using var retriever = new PostgresHybridRetriever(embedder, admin, new PostgresHybridOptions(), new AmbientRetrievalContextAccessor());
                IReadOnlyList<SmartDocs.Core.Documents.RetrievalResult> hits;
                using (AmbientRetrievalContextAccessor.Begin(Context(host.Tenant, generationId, physical)))
                {
                    hits = await retriever.RetrieveAsync("parental leave weeks", topK: 3);
                }
                Assert.Contains(hits, h => h.Chunk.DocumentId == "parental");
                Assert.All(hits, h => Assert.Equal(host.Tenant, h.Chunk.Metadata.TenantId));

                // The published table cannot be dropped while the pointer row names it.
                await Assert.ThrowsAsync<InvalidOperationException>(() => backend.Provisioner.DropAsync(published));
            }
        }
        finally
        {
            await using (var row = admin.CreateCommand($"DELETE FROM \"{PostgresGenerationPointer.DefaultTableName}\" WHERE \"name\" = @name"))
            {
                row.Parameters.AddWithValue("name", alias);
                try { await row.ExecuteNonQueryAsync(); } catch (PostgresException) { /* best-effort cleanup */ }
            }
            if (!pointerTableExisted)
            {
                // The run created the pointer table: leave the database as it found it.
                await using var dropPointer = admin.CreateCommand(
                    $"DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM \"{PostgresGenerationPointer.DefaultTableName}\") THEN DROP TABLE \"{PostgresGenerationPointer.DefaultTableName}\"; END IF; END $$");
                try { await dropPointer.ExecuteNonQueryAsync(); } catch (PostgresException) { /* best-effort cleanup */ }
            }
            if (physical is not null)
            {
                await using var drop = admin.CreateCommand($"DROP TABLE IF EXISTS \"{physical}\"");
                await drop.ExecuteNonQueryAsync();
            }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { /* best-effort cleanup */ }
        }
    }

    private static RetrievalContext Context(string tenant, string generationId, string table) => new()
    {
        TenantId = tenant,
        SubjectId = "alice",
        Security = new SecurityContext("Internal", null, null),
        AclPolicyVersion = "itest",
        IndexGeneration = generationId,
        PhysicalIndexName = table,
        RequestId = "req-itest",
    };
}
