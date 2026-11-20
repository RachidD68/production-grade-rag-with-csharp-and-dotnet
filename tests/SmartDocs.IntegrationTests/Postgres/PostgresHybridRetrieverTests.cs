using Npgsql;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.IntegrationTests.Postgres;

/// <summary>
/// <see cref="PostgresHybridRetriever"/> against a live PostgreSQL with <c>pgvector</c>:
/// the fused results join back to the right row when two tenants hold the same chunk id
/// and a pre-tenancy row has null stamps, so every result carries its own stamps and its
/// own text. Gated behind <c>RUN_POSTGRES_INTEGRATION=1</c> plus
/// <c>POSTGRES_CONNECTION_STRING</c>; the database must allow <c>CREATE EXTENSION vector</c>
/// (or have it already). Each run uses its own throw-away table.
/// </summary>
[Trait("Category", "RealPostgres")]
public sealed class PostgresHybridRetrieverTests
{
    private const string GateVar = "RUN_POSTGRES_INTEGRATION";
    private const string HowToRun = "set POSTGRES_CONNECTION_STRING to a PostgreSQL with pgvector you may create tables in";
    private const string ChunkId = "doc-1#0";

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task Fused_results_keep_each_rows_stamps_when_tenants_share_a_chunk_id()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");

        await using var dataSource = NpgsqlDataSource.Create(connectionString!);
        var table = $"sd_itest_hybrid_{Guid.NewGuid():N}";
        try
        {
            await CreateTableAsync(dataSource, table);
            await InsertAsync(dataSource, table, tenant: "tenant-a", version: "v1", text: "remote work policy of tenant alpha");
            await InsertAsync(dataSource, table, tenant: "tenant-b", version: "v1", text: "remote work policy of tenant bravo");
            await InsertAsync(dataSource, table, tenant: null, version: null, text: "remote work policy before tenancy");

            await using var retriever = new PostgresHybridRetriever(
                new FixedEmbeddings(), dataSource, new PostgresHybridOptions { TableName = table });

            var results = await retriever.RetrieveAsync("remote work", topK: 10);

            // Three rows share the chunk id: each fused entry joins back to its own row only.
            Assert.Equal(3, results.Count);
            Assert.All(results, r => Assert.Equal(ChunkId, r.Chunk.ChunkId));
            Assert.Equal(results.Count, results.Select(r => r.Chunk.StorageKey).Distinct().Count());

            var alpha = Assert.Single(results, r => r.Chunk.Metadata.TenantId == "tenant-a");
            Assert.Contains("alpha", alpha.Chunk.Text, StringComparison.Ordinal);
            Assert.Equal("v1", alpha.Chunk.Metadata.DocumentVersion);

            var bravo = Assert.Single(results, r => r.Chunk.Metadata.TenantId == "tenant-b");
            Assert.Contains("bravo", bravo.Chunk.Text, StringComparison.Ordinal);

            // The null-stamp row matches itself (IS NOT DISTINCT FROM), and only itself.
            var legacy = Assert.Single(results, r => r.Chunk.Metadata.TenantId is null);
            Assert.Null(legacy.Chunk.Metadata.DocumentVersion);
            Assert.Contains("before tenancy", legacy.Chunk.Text, StringComparison.Ordinal);

            // Every row is hit by both legs, so each fused score is the sum of two RRF terms.
            Assert.All(results, r => Assert.True(r.Score > 1.0 / (PostgresHybridRetriever.RrfConstant + 10),
                $"row of {r.Chunk.Metadata.TenantId ?? "(null)"} was fused from one leg only (score {r.Score})"));
        }
        finally
        {
            await using var drop = dataSource.CreateCommand($"DROP TABLE IF EXISTS \"{table}\"");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public async Task A_scoped_query_returns_only_the_callers_row_of_a_shared_chunk_id()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");

        await using var dataSource = NpgsqlDataSource.Create(connectionString!);
        var table = $"sd_itest_hybrid_{Guid.NewGuid():N}";
        try
        {
            await CreateTableAsync(dataSource, table);
            await InsertAsync(dataSource, table, tenant: "tenant-a", version: "v1", text: "remote work policy of tenant alpha");
            await InsertAsync(dataSource, table, tenant: "tenant-b", version: "v1", text: "remote work policy of tenant bravo");
            await InsertAsync(dataSource, table, tenant: null, version: null, text: "remote work policy before tenancy");

            await using var retriever = new PostgresHybridRetriever(
                new FixedEmbeddings(), dataSource, new PostgresHybridOptions(), new AmbientRetrievalContextAccessor());

            IReadOnlyList<RetrievalResult> results;
            using (AmbientRetrievalContextAccessor.Begin(Context("tenant-b", table)))
            {
                results = await retriever.RetrieveAsync("remote work", topK: 10);
            }

            var only = Assert.Single(results);
            Assert.Equal("tenant-b", only.Chunk.Metadata.TenantId);
            Assert.Contains("bravo", only.Chunk.Text, StringComparison.Ordinal);
        }
        finally
        {
            await using var drop = dataSource.CreateCommand($"DROP TABLE IF EXISTS \"{table}\"");
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static RetrievalContext Context(string tenant, string table) => new()
    {
        TenantId = tenant,
        SubjectId = "alice",
        Security = new SecurityContext("Internal", null, null),
        AclPolicyVersion = "itest",
        IndexGeneration = "g-itest",
        PhysicalIndexName = table,
        RequestId = "req-itest",
    };

    private static async Task CreateTableAsync(NpgsqlDataSource dataSource, string table)
    {
        await using (var ext = dataSource.CreateCommand("CREATE EXTENSION IF NOT EXISTS vector"))
        {
            await ext.ExecuteNonQueryAsync();
        }
        await using var create = dataSource.CreateCommand($"""
            CREATE TABLE "{table}" (
                chunk_id text NOT NULL,
                document_id text NOT NULL,
                chunk_index integer NOT NULL,
                text text NOT NULL,
                embedding vector(3) NOT NULL,
                text_tsv tsvector GENERATED ALWAYS AS (to_tsvector('english', text)) STORED,
                start_offset integer NOT NULL,
                end_offset integer NOT NULL,
                silo text NOT NULL,
                department text NOT NULL,
                office text NOT NULL,
                confidentiality text NOT NULL,
                document_type text NOT NULL,
                fiscal_year integer NOT NULL,
                author text NOT NULL,
                last_modified date NOT NULL,
                title text NOT NULL,
                tenant_id text NULL,
                access_group text NULL,
                document_version text NULL,
                index_generation text NULL
            );
            CREATE INDEX ON "{table}" (chunk_id);
            """);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task InsertAsync(NpgsqlDataSource dataSource, string table, string? tenant, string? version, string text)
    {
        await using var insert = dataSource.CreateCommand($"""
            INSERT INTO "{table}" (chunk_id, document_id, chunk_index, text, embedding, start_offset, end_offset,
                silo, department, office, confidentiality, document_type, fiscal_year, author, last_modified, title,
                tenant_id, access_group, document_version, index_generation)
            VALUES (@chunk_id, 'doc-1', 0, @text, '[1,0,0]'::vector, 0, @end_offset,
                'hr-policies', 'HR', 'Paris', 'Internal', 'Policy', 2026, 'author', DATE '2026-01-01', 'Remote work',
                @tenant_id, NULL, @document_version, 'g-itest')
            """);
        insert.Parameters.AddWithValue("chunk_id", ChunkId);
        insert.Parameters.AddWithValue("text", text);
        insert.Parameters.AddWithValue("end_offset", text.Length);
        insert.Parameters.Add(new NpgsqlParameter("tenant_id", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tenant ?? DBNull.Value });
        insert.Parameters.Add(new NpgsqlParameter("document_version", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)version ?? DBNull.Value });
        await insert.ExecuteNonQueryAsync();
    }

    /// <summary>Every text embeds to the same unit vector, so the dense leg ranks every row.</summary>
    private sealed class FixedEmbeddings : IEmbeddingService
    {
        private static readonly float[] UnitVector = [1f, 0f, 0f];

        public string EmbeddingModel => "itest-fixed";

        public int Dimensions => 3;

        public Task<EmbeddedChunk> EmbedAsync(DocumentChunk chunk, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EmbeddedChunk(chunk, UnitVector, EmbeddingModel));

        public Task<ReadOnlyMemory<float>> EmbedQueryAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(UnitVector);

        public async IAsyncEnumerable<EmbeddedChunk> EmbedAsync(
            IAsyncEnumerable<DocumentChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in chunks.WithCancellation(cancellationToken))
            {
                yield return await EmbedAsync(chunk, cancellationToken);
            }
        }
    }
}
