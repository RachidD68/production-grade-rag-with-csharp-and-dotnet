using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Generations;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.UnitTests.Retrieval;

/// <summary>
/// Unit tests for the pure, database-free helpers of
/// <see cref="PostgresHybridRetriever"/> — the RRF-in-SQL builder and the
/// pgvector literal formatter. No live PostgreSQL is required (or used).
/// </summary>
public sealed class PostgresHybridSqlTests
{
    [Fact]
    public void BuildHybridSql_uses_rrf_constant_60_in_both_legs()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions());

        // c = 60 must appear in the fused scoring (matches RrfMerger / FusionService).
        Assert.Equal(60, PostgresHybridRetriever.RrfConstant);
        Assert.Contains("1.0 / (60 + d.rank)", sql, StringComparison.Ordinal);
        Assert.Contains("1.0 / (60 + s.rank)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_uses_cosine_operator_and_full_text_search()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions());

        // Dense leg ranks by the pgvector cosine-distance operator.
        Assert.Contains("<=> @embedding::vector", sql, StringComparison.Ordinal);
        // Sparse leg ranks by cover-density FTS (ts_rank_cd + websearch_to_tsquery).
        Assert.Contains("ts_rank_cd", sql, StringComparison.Ordinal);
        Assert.Contains("websearch_to_tsquery('english', @query)", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_quotes_configured_identifiers()
    {
        var options = new PostgresHybridOptions
        {
            TableName = "doc_chunks",
            EmbeddingColumn = "emb",
            TsVectorColumn = "fts",
        };

        var sql = PostgresHybridRetriever.BuildHybridSql(options);

        Assert.Contains("\"doc_chunks\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"emb\" <=> @embedding::vector", sql, StringComparison.Ordinal);
        Assert.Contains("\"fts\" @@ websearch_to_tsquery", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatVectorLiteral_renders_pgvector_bracket_form()
    {
        var literal = PostgresHybridRetriever.FormatVectorLiteral(new float[] { 0.5f, -1.25f, 2f });

        Assert.Equal("[0.5,-1.25,2]", literal);
    }

    [Fact]
    public void FormatVectorLiteral_handles_empty_vector()
    {
        var literal = PostgresHybridRetriever.FormatVectorLiteral(ReadOnlySpan<float>.Empty);

        Assert.Equal("[]", literal);
    }

    [Fact]
    public void BuildSparseQueryVector_dedupes_terms_and_accumulates_frequency()
    {
        var (values, indices) = QdrantHybridRetriever.BuildSparseQueryVector("alpha beta alpha");

        // Two distinct terms -> two sparse dimensions.
        Assert.Equal(2, values.Length);
        Assert.Equal(values.Length, indices.Length);
        // The repeated term accumulates a term frequency of 2.
        Assert.Contains(2f, values);
        Assert.Contains(1f, values);
    }

    // ----- Second edition: stamps, the pinned table and the context filter -----

    [Fact]
    public void BuildHybridSql_reads_the_four_row_stamps()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions());

        Assert.Contains("t.\"tenant_id\", t.\"access_group\", t.\"document_version\", t.\"index_generation\"", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_selects_null_for_an_unmapped_stamp_column()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions { IndexGenerationColumn = null });

        Assert.Contains("t.\"document_version\", NULL::text", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("index_generation", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_reads_the_pinned_table_in_both_legs_and_the_join()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions(), tableName: "smartdocs__g-20261119-002");

        Assert.Equal(3, CountOf(sql, "\"smartdocs__g-20261119-002\""));
        Assert.DoesNotContain("\"chunks\"", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_ands_the_filter_into_both_legs_and_the_outer_select()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(
            new PostgresHybridOptions(), legFilterSql: "\"tenant_id\" = @f0", outerFilterSql: "t.\"tenant_id\" = @f0");

        // Dense leg: a WHERE of its own. Sparse leg: ANDed after the full-text match.
        var dense = sql.IndexOf("WHERE (\"tenant_id\" = @f0)", StringComparison.Ordinal);
        Assert.True(dense >= 0 && dense < sql.IndexOf("sparse AS", StringComparison.Ordinal), "the dense leg is not filtered");
        Assert.Contains("@@ websearch_to_tsquery('english', @query) AND (\"tenant_id\" = @f0)", sql, StringComparison.Ordinal);
        var outer = sql.IndexOf("WHERE (t.\"tenant_id\" = @f0)", StringComparison.Ordinal);
        Assert.True(outer > sql.LastIndexOf("JOIN", StringComparison.Ordinal), "the outer select is not filtered");
    }

    [Fact]
    public void BuildHybridSql_joins_on_the_row_key_column_when_one_is_configured()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions { RowKeyColumn = "storage_key" });

        Assert.Contains("SELECT \"storage_key\" AS row_key", sql, StringComparison.Ordinal);
        Assert.Contains("JOIN \"chunks\" t ON t.\"storage_key\" = f.row_key", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_keys_rows_by_the_storage_key_when_no_row_key_column_is_configured()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions());

        // Two versions of doc-1#0 are two rows: keyed by (tenant, chunk id, version), each
        // fused entry joins back to exactly its own row, never to every version of the chunk.
        // The legs carry the three key parts as separate columns.
        Assert.Equal(2, CountOf(sql, "SELECT \"chunk_id\" AS key_chunk_id, \"tenant_id\" AS key_tenant_id, \"document_version\" AS key_document_version,"));
        Assert.Contains(
            "FULL OUTER JOIN sparse s ON d.key_chunk_id = s.key_chunk_id "
            + "AND d.key_tenant_id IS NOT DISTINCT FROM s.key_tenant_id "
            + "AND d.key_document_version IS NOT DISTINCT FROM s.key_document_version",
            sql, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECT \"chunk_id\" AS row_key", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_joins_the_table_back_on_plain_chunk_id_equality_so_an_index_can_serve_it()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions());

        // The outer join compares the indexed column itself, never an expression built over
        // it, so a btree on chunk_id (or the primary key) serves the lookup; the null-safe
        // stamp comparisons are residual filters on the rows that index scan returns.
        Assert.Contains(
            "JOIN \"chunks\" t ON t.\"chunk_id\" = f.key_chunk_id "
            + "AND t.\"tenant_id\" IS NOT DISTINCT FROM f.key_tenant_id "
            + "AND t.\"document_version\" IS NOT DISTINCT FROM f.key_document_version",
            sql, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonb_build_array(t.", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonb_build_array", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_keys_an_unmapped_stamp_as_a_null_key_part()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions { DocumentVersionColumn = null });

        // No version column: the legs select NULL for that key part and the outer join
        // compares only the parts the table has.
        Assert.Equal(2, CountOf(sql, "SELECT \"chunk_id\" AS key_chunk_id, \"tenant_id\" AS key_tenant_id, NULL::text AS key_document_version,"));
        Assert.Contains(
            "JOIN \"chunks\" t ON t.\"chunk_id\" = f.key_chunk_id AND t.\"tenant_id\" IS NOT DISTINCT FROM f.key_tenant_id\n",
            sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"document_version\"", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildHybridSql_keys_by_the_chunk_id_alone_when_the_table_has_no_stamp_columns()
    {
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions { TenantIdColumn = null, DocumentVersionColumn = null });

        Assert.Contains("SELECT \"chunk_id\" AS row_key", sql, StringComparison.Ordinal);
        Assert.Contains("JOIN \"chunks\" t ON t.\"chunk_id\" = f.row_key", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_are_deduplicated_on_the_storage_key_keeping_the_best_score()
    {
        var v1 = Result("sha-v1", 0.9);
        var rows = new[] { v1, Result("sha-v1", 0.5), Result("sha-v2", 0.4), Result("sha-v2", 0.3) };

        var distinct = PostgresHybridRetriever.DistinctByStorageKey(rows);

        Assert.Equal(2, distinct.Count);
        Assert.Same(v1, distinct[0]);
        Assert.Equal("sha-v2", distinct[1].Chunk.Metadata.DocumentVersion);
        Assert.Equal(distinct.Count, distinct.Select(r => r.Chunk.StorageKey).Distinct().Count());
    }

    [Fact]
    public void BuildStatement_refuses_a_pinned_table_name_postgres_would_truncate()
    {
        var name = "smartdocs__" + new string('g', 53); // 64 bytes: one over NAMEDATALEN - 1
        var ctx = SmartDocs.UnitTests.Contracts.AuthorizationFixtures.Context(tenant: "tenant-a", physicalIndex: name);

        Assert.Throws<ArgumentException>(() => PostgresHybridRetriever.BuildStatement(new PostgresHybridOptions(), ctx));
    }

    [Fact]
    public void BuildHybridSql_counts_identifier_length_in_utf8_bytes()
    {
        Assert.Throws<ArgumentException>(() => PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions(), tableName: new string('é', 32)));
        var sql = PostgresHybridRetriever.BuildHybridSql(new PostgresHybridOptions(), tableName: new string('g', 63));
        Assert.Contains("\"" + new string('g', 63) + "\"", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Pointer_refuses_a_table_name_over_63_bytes()
    {
        using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1");

        Assert.Throws<ArgumentException>(() => new PostgresGenerationPointer(dataSource, "smartdocs", new string('p', 64)));
    }

    [Fact]
    public async Task Pointer_refuses_to_publish_a_physical_index_postgres_would_truncate()
    {
        await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1");
        var pointer = new PostgresGenerationPointer(dataSource, "smartdocs");
        var id = "g-" + new string('9', 51);
        var next = new IndexGeneration(id, IndexGenerationState.Ready, "smartdocs__" + id,
            new IndexGenerationSpec(new EmbeddingProfile("m", 3, "cosine"), "c", [], "pgvector/hnsw/v1"),
            1, DateTimeOffset.UnixEpoch, []);

        await Assert.ThrowsAsync<ArgumentException>(() => pointer.TryCompareAndSwapAsync(null, next).AsTask());
    }

    [Fact]
    public void BuildStatement_reads_the_pinned_table_and_binds_one_filter_shared_by_the_legs_and_the_outer_select()
    {
        var ctx = SmartDocs.UnitTests.Contracts.AuthorizationFixtures.Context(
            tenant: "tenant-a", clearance: "Internal", groups: ["hr"], physicalIndex: "smartdocs__g-20261119-002");

        var (sql, parameters) = PostgresHybridRetriever.BuildStatement(new PostgresHybridOptions(), ctx);

        // The table executed is the generation the request is pinned to, never the configured default.
        Assert.Equal(3, CountOf(sql, "\"smartdocs__g-20261119-002\""));
        Assert.DoesNotContain("\"chunks\"", sql, StringComparison.Ordinal);

        // The compiled context filter appears three times: dense leg, sparse leg, outer select.
        var placeholders = System.Text.RegularExpressions.Regex.Matches(sql, "@f[0-9]+")
            .Select(m => m.Value[1..]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(placeholders);
        Assert.Equal(placeholders, parameters.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray());
        foreach (var name in placeholders)
        {
            Assert.Equal(3, CountOf(sql, "@" + name + ")") + CountOf(sql, "@" + name + " ") + CountOf(sql, "@" + name + ","));
        }
        Assert.Equal(3, CountOf(sql, "\"tenant_id\" = @"));
        Assert.Contains("t.\"tenant_id\" = @", sql, StringComparison.Ordinal);
        Assert.Contains(parameters, p => p.Value is "tenant-a");
    }

    [Fact]
    public void BuildStatement_of_two_contexts_binds_each_tenant_without_sharing_values()
    {
        var a = PostgresHybridRetriever.BuildStatement(new PostgresHybridOptions(), SmartDocs.UnitTests.Contracts.AuthorizationFixtures.Context(tenant: "tenant-a"));
        var b = PostgresHybridRetriever.BuildStatement(new PostgresHybridOptions(), SmartDocs.UnitTests.Contracts.AuthorizationFixtures.Context(tenant: "tenant-b"));

        Assert.Equal(a.Sql, b.Sql);
        Assert.Contains(a.Parameters, p => p.Value is "tenant-a");
        Assert.DoesNotContain(a.Parameters, p => p.Value is "tenant-b");
        Assert.Contains(b.Parameters, p => p.Value is "tenant-b");
    }

    [Fact]
    public async Task With_an_accessor_but_no_context_the_retriever_refuses_before_querying()
    {
        await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1");
        await using var retriever = new PostgresHybridRetriever(
            new UnusedEmbeddings(), dataSource, contextAccessor: new AmbientRetrievalContextAccessor());

        var ex = await Assert.ThrowsAsync<RetrievalContextRequiredException>(() => retriever.RetrieveAsync("remote work", 5));

        Assert.Equal(DisclosureBoundary.VectorSearch, ex.Boundary);
    }

    // ----- PostgresGenerationPointer: row compare-and-swap ----------------

    [Fact]
    public void Pointer_swap_is_a_conditional_update_on_the_revision()
    {
        var sql = PostgresGenerationPointer.UpdateSql(PostgresGenerationPointer.DefaultTableName);

        Assert.Equal(
            "UPDATE \"smartdocs_active_generation\" SET \"generation_id\" = @generation_id, \"physical_index\" = @physical_index, \"revision\" = \"revision\" + 1 "
            + "WHERE \"name\" = @name AND \"revision\" = @expected",
            sql);
    }

    [Fact]
    public void Pointer_first_publish_inserts_and_does_nothing_on_conflict()
    {
        var sql = PostgresGenerationPointer.InsertSql(PostgresGenerationPointer.DefaultTableName);

        Assert.Equal(
            "INSERT INTO \"smartdocs_active_generation\" (\"name\", \"generation_id\", \"physical_index\", \"revision\") "
            + "VALUES (@name, @generation_id, @physical_index, 1) ON CONFLICT (\"name\") DO NOTHING",
            sql);
    }

    [Fact]
    public void Pointer_table_has_the_spec_columns()
    {
        var sql = PostgresGenerationPointer.CreateTableSql(PostgresGenerationPointer.DefaultTableName);

        Assert.Equal(
            "CREATE TABLE IF NOT EXISTS \"smartdocs_active_generation\" (\"name\" text PRIMARY KEY, \"generation_id\" text NOT NULL, "
            + "\"physical_index\" text NOT NULL, \"revision\" bigint NOT NULL)",
            sql);
    }

    [Fact]
    public async Task Pointer_swap_with_a_non_numeric_expected_revision_loses_without_a_round_trip()
    {
        await using var dataSource = Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=1");
        var pointer = new PostgresGenerationPointer(dataSource, "smartdocs");
        var expected = new ActiveGeneration("g-1", "smartdocs__g-1", "\"0x01\"");
        var next = new IndexGeneration("g-2", IndexGenerationState.Ready, "smartdocs__g-2",
            new IndexGenerationSpec(new EmbeddingProfile("m", 3, "cosine"), "c", [], "pgvector/hnsw/v1"),
            1, DateTimeOffset.UnixEpoch, []);

        Assert.Equal("postgres-row", pointer.Kind);
        Assert.False(await pointer.TryCompareAndSwapAsync(expected, next));
    }

    private static RetrievalResult Result(string version, double score)
    {
        var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work")
        { TenantId = "tenant-a", DocumentVersion = version };
        return new RetrievalResult(new DocumentChunk("doc-1#0", "doc-1", 0, "text " + version, 0, 10, metadata), score);
    }

    private static int CountOf(string haystack, string needle)
    {
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    private sealed class UnusedEmbeddings : IEmbeddingService
    {
        public string EmbeddingModel => "unused";

        public int Dimensions => 3;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("not expected");

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("not expected: the scope is checked first");

        public IAsyncEnumerable<EmbeddedChunk> EmbedAsync(IAsyncEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("not expected");
    }
}
