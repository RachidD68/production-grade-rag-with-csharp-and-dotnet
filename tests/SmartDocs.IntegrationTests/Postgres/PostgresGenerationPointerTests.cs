using Npgsql;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;

namespace SmartDocs.IntegrationTests.Postgres;

/// <summary>
/// <see cref="PostgresGenerationPointer"/> against a live PostgreSQL: the row
/// compare-and-swap succeeds once and fails on a stale expected revision, and a second
/// first-writer loses on the primary key. Gated behind <c>RUN_POSTGRES_INTEGRATION=1</c>
/// plus <c>POSTGRES_CONNECTION_STRING</c>. Each run uses its own throw-away table.
/// </summary>
[Trait("Category", "RealPostgres")]
public sealed class PostgresGenerationPointerTests
{
    private const string GateVar = "RUN_POSTGRES_INTEGRATION";
    private const string HowToRun = "set POSTGRES_CONNECTION_STRING to a PostgreSQL you may create tables in";

    private static IndexGeneration Generation(string id) => new(
        id,
        IndexGenerationState.Ready,
        $"smartdocs__{id}",
        new IndexGenerationSpec(new EmbeddingProfile("itest", 4, "cosine"), "fixed-512",
            [new ParserIdentity("markdown-frontmatter", "2.0.0")], "pgvector/hnsw/v1"),
        1,
        DateTimeOffset.UtcNow,
        []);

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Row_swap_succeeds_once_and_fails_on_a_stale_expected_revision()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");

        await using var dataSource = NpgsqlDataSource.Create(connectionString!);
        var table = $"sd_itest_pointer_{Guid.NewGuid():N}";
        await using var pointer = new PostgresGenerationPointer(dataSource, "smartdocs", table);

        try
        {
            await pointer.EnsureTableExistsAsync();
            await pointer.EnsureTableExistsAsync(); // idempotent

            Assert.Null(await pointer.ReadAsync());
            Assert.True(await pointer.TryCompareAndSwapAsync(null, Generation("g-20261119-001")));
            Assert.False(await pointer.TryCompareAndSwapAsync(null, Generation("g-20261119-002")));

            var atG1 = await pointer.ReadAsync();
            Assert.Equal(new ActiveGeneration("g-20261119-001", "smartdocs__g-20261119-001", "1"), atG1);

            Assert.True(await pointer.TryCompareAndSwapAsync(atG1, Generation("g-20261119-002")));
            Assert.False(await pointer.TryCompareAndSwapAsync(atG1, Generation("g-20261119-003")));

            Assert.Equal(new ActiveGeneration("g-20261119-002", "smartdocs__g-20261119-002", "2"), await pointer.ReadAsync());
        }
        finally
        {
            await using var drop = dataSource.CreateCommand($"DROP TABLE IF EXISTS \"{table}\"");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
