using Npgsql;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.VectorStores;

/// <summary>
/// <see cref="PostgresGenerationIndexProvisioner"/> and <see cref="PostgresVectorStore"/>
/// without a database: the DDL of a generation table, the statements the store runs, and
/// the provisioner's reader path. The live leg is
/// <c>SmartDocs.IntegrationTests.Postgres.PostgresGenerationProvisionerIntegrationTests</c>.
/// </summary>
public sealed class PostgresGenerationProvisionerTests
{
    [Theory]
    [InlineData("cosine", "vector_cosine_ops")]
    [InlineData("dot", "vector_ip_ops")]
    [InlineData("euclid", "vector_l2_ops")]
    public void The_generation_table_has_the_hybrid_columns_and_an_hnsw_index_of_its_distance(string distance, string opsClass)
    {
        var ddl = string.Join("\n", PostgresVectorStore.CreateStatements("smartdocs__g-20261125-001", 256, distance));

        Assert.Contains("CREATE EXTENSION IF NOT EXISTS vector", ddl, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS \"smartdocs__g-20261125-001\"", ddl, StringComparison.Ordinal);
        Assert.Contains("\"row_key\" text PRIMARY KEY", ddl, StringComparison.Ordinal);
        Assert.Contains("\"embedding\" vector(256) NOT NULL", ddl, StringComparison.Ordinal);
        // The column the hybrid retriever's sparse leg ranks with ts_rank_cd.
        Assert.Contains("\"text_tsv\" tsvector GENERATED ALWAYS AS (to_tsvector('english', \"text\")) STORED", ddl, StringComparison.Ordinal);
        Assert.Contains($"USING hnsw (\"embedding\" {opsClass})", ddl, StringComparison.Ordinal);
        Assert.Contains("USING gin (\"text_tsv\")", ddl, StringComparison.Ordinal);
        foreach (var stamp in new[] { "tenant_id", "access_group", "document_version", "index_generation" })
        {
            Assert.Contains($"\"{stamp}\" text NULL", ddl, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Index_names_stay_valid_for_a_63_byte_table_name()
    {
        var table = new string('t', 63);

        var statements = PostgresVectorStore.CreateStatements(table, 4, "cosine");

        Assert.All(statements.Where(s => s.StartsWith("CREATE INDEX", StringComparison.Ordinal)), s =>
        {
            var name = s.Split('"')[1];
            Assert.True(name.Length <= 63, name);
            Assert.StartsWith("ix_", name, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void An_unknown_distance_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PostgresVectorStore.CreateStatements("t", 4, "manhattan"));
        Assert.Throws<ArgumentException>(() => new PostgresVectorStore(DataSource(), "t", 4, "manhattan"));
    }

    [Fact]
    public void Search_ranks_by_the_distance_operator_with_the_filter_in_the_where_clause()
    {
        var sql = PostgresVectorStore.SearchSql("smartdocs__g-1", "cosine", "\"tenant_id\" = @f0");

        Assert.Contains("FROM \"smartdocs__g-1\" WHERE (\"tenant_id\" = @f0)", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"embedding\" <=> @embedding::vector LIMIT @topk", sql, StringComparison.Ordinal);
        Assert.Equal(0.75, PostgresVectorStore.ScoreOf("cosine", 0.25), 6);
        Assert.Equal(0.5, PostgresVectorStore.ScoreOf("dot", -0.5), 6);
        Assert.Equal(0.5, PostgresVectorStore.ScoreOf("euclid", 1.0), 6);
    }

    [Fact]
    public void Upsert_is_keyed_by_the_storage_key_and_binds_every_stamp()
    {
        var chunk = Embedded(tenant: "tenant-a", version: "v2");

        var sql = PostgresVectorStore.UpsertSql("smartdocs__g-1");
        var row = PostgresVectorStore.RowOf(chunk).ToDictionary(p => p.Name, p => p.Value);

        Assert.Contains("ON CONFLICT (\"row_key\") DO UPDATE SET", sql, StringComparison.Ordinal);
        Assert.Contains("@embedding::vector", sql, StringComparison.Ordinal);
        Assert.Equal(chunk.Chunk.StorageKey.ToPointKey(), row["row_key"]);
        Assert.Equal("tenant-a", row["tenant_id"]);
        Assert.Equal("v2", row["document_version"]);
        Assert.Equal("[1,0,0,0]", row["embedding"]);
        Assert.Null(row["access_group"]);
        // Every bound parameter appears in the statement.
        Assert.All(row.Keys, name => Assert.Contains("@" + name, sql, StringComparison.Ordinal));
    }

    [Fact]
    public void Scroll_pages_by_row_key_in_one_collation()
    {
        var sql = PostgresVectorStore.ScrollSql("smartdocs__g-1", "\"document_id\" = ANY(@f0)", hasCursor: true);

        Assert.Contains("WHERE (\"document_id\" = ANY(@f0)) AND \"row_key\" COLLATE \"C\" > @after", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"row_key\" COLLATE \"C\" LIMIT @page", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_is_the_reader_path_over_the_generation_table()
    {
        using var dataSource = DataSource();
        var provisioner = new PostgresGenerationIndexProvisioner(dataSource);

        var store = Assert.IsType<PostgresVectorStore>(provisioner.Open(Generation("g-20261125-001")));

        Assert.Equal("smartdocs__g-20261125-001", store.CollectionName);
        Assert.Throws<ArgumentException>(() => provisioner.Open(Generation("g-1") with { PhysicalIndexName = new string('x', 64) }));
    }

    [Fact]
    public void Drop_checks_the_pointer_rows_before_it_drops_the_table()
    {
        Assert.Equal(
            "SELECT \"name\" FROM \"smartdocs_active_generation\" WHERE \"physical_index\" = @physical_index LIMIT 1",
            PostgresGenerationIndexProvisioner.PointerCheckSql(PostgresGenerationPointer.DefaultTableName));
        Assert.Equal("DROP TABLE IF EXISTS \"smartdocs__g-1\"", PostgresGenerationIndexProvisioner.DropSql("smartdocs__g-1"));
    }

    private static NpgsqlDataSource DataSource() => NpgsqlDataSource.Create("Host=localhost;Database=unit-test-never-connects");

    private static IndexGeneration Generation(string id) => new(
        id, IndexGenerationState.Preparing, $"smartdocs__{id}",
        new IndexGenerationSpec(new EmbeddingProfile("test-model", 4, "cosine"), "fixed-512", [], PostgresGenerationIndexProvisioner.IndexFormat),
        1, DateTimeOffset.UnixEpoch, []);

    private static EmbeddedChunk Embedded(string? tenant, string? version)
    {
        var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work")
        {
            TenantId = tenant,
            DocumentVersion = version,
        };
        return new EmbeddedChunk(new DocumentChunk("doc-1#0", "doc-1", 0, "Remote work.", 0, 12, metadata), new float[] { 1, 0, 0, 0 }, "test-model");
    }
}
