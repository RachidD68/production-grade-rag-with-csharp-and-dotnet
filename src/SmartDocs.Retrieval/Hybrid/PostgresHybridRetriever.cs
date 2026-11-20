using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Npgsql;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;

namespace SmartDocs.Retrieval.Hybrid;

/// <summary>
/// Single-store hybrid retriever over PostgreSQL with the <c>pgvector</c> and
/// full-text-search extensions. Unlike <see cref="SmartDocs.Retrieval.HybridRetriever"/>
/// (which fans out to two separate <see cref="IRetriever"/>s and fuses the
/// results in process), this adapter performs dense ranking, sparse ranking,
/// and Reciprocal Rank Fusion <em>inside a single SQL round-trip</em> — the
/// "the database is the hybrid" pattern Chapter 14 teaches.
/// </summary>
/// <remarks>
/// <para>
/// The query embedding is produced by the injected <see cref="IEmbeddingService"/>
/// (mirroring <see cref="SmartDocs.Retrieval.DenseRetriever"/>, so the query gets the
/// model's query-task prefix) and passed to Postgres as a <c>::vector</c> text
/// literal — no separate pgvector binding package is required.
/// </para>
/// <para>
/// With an <see cref="IRetrievalContextAccessor"/> the retriever is request-scoped:
/// each query needs an ambient <see cref="RetrievalContext"/> (otherwise it throws
/// <see cref="RetrievalContextRequiredException"/> before touching the database),
/// reads the table named by <see cref="RetrievalContext.PhysicalIndexName"/> (the
/// generation the request was pinned to at start, through
/// <c>PostgresGenerationPointer</c>), and ANDs <c>ctx.ToFilter()</c>, compiled to
/// bound SQL parameters, into both legs and the outer select. A filter that does not
/// compile fails closed: there is no post-filter in SQL.
/// </para>
/// <para>
/// Each row's four stamps (<c>tenant_id</c>, <c>access_group</c>,
/// <c>document_version</c>, <c>index_generation</c>) are read back onto
/// <see cref="DocumentMetadata"/>; map a column to <see langword="null"/> in
/// <see cref="PostgresHybridOptions"/> for a table that lacks it.
/// </para>
/// <para>
/// This is an integration adapter: it is build-verified and correct-by-construction
/// but not exercised in CI, because it needs a live PostgreSQL with the
/// <c>vector</c> extension, a <c>tsvector</c> column, and a populated table. It
/// follows the same "verified, not CI-run" policy as
/// <see cref="VectorStores.QdrantVectorStore"/> and
/// <see cref="VectorStores.AzureAiSearchVectorStore"/>.
/// </para>
/// </remarks>
public sealed class PostgresHybridRetriever : IRetriever, IAsyncDisposable
{
    /// <summary>The Reciprocal Rank Fusion constant (c = 60), matching <see cref="SmartDocs.Retrieval.RrfMerger"/>.</summary>
    public const int RrfConstant = 60;

    private readonly IEmbeddingService _embeddings;
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly PostgresHybridOptions _options;
    private readonly string _sql;
    private readonly IRetrievalContextAccessor? _contextAccessor;

    /// <summary>
    /// Creates the retriever over a connection string. The retriever builds and
    /// owns an <see cref="NpgsqlDataSource"/>, so it is responsible for disposing
    /// it — see <see cref="DisposeAsync"/>.
    /// </summary>
    /// <param name="embeddings">Embeds the query (query-task prefix applied).</param>
    /// <param name="connectionString">A standard Npgsql connection string.</param>
    /// <param name="options">Table/column configuration. Defaults are sensible for the book's schema.</param>
    /// <param name="contextAccessor">
    /// When set, each query reads the pinned table and the base filter of the ambient
    /// <see cref="RetrievalContext"/>, and a query without one is refused.
    /// </param>
    public PostgresHybridRetriever(
        IEmbeddingService embeddings,
        string connectionString,
        PostgresHybridOptions? options = null,
        IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _embeddings = embeddings;
        _options = options ?? new PostgresHybridOptions();
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _ownsDataSource = true;
        _sql = BuildHybridSql(_options);
        _contextAccessor = contextAccessor;
    }

    /// <summary>
    /// Creates the retriever over a caller-owned <see cref="NpgsqlDataSource"/>.
    /// The caller retains ownership; <see cref="DisposeAsync"/> will not dispose
    /// the supplied data source (it is typically pooled and DI-managed).
    /// </summary>
    /// <param name="embeddings">Embeds the query (query-task prefix applied).</param>
    /// <param name="dataSource">A configured, caller-owned Npgsql data source.</param>
    /// <param name="options">Table/column configuration. Defaults are sensible for the book's schema.</param>
    /// <param name="contextAccessor">
    /// When set, each query reads the pinned table and the base filter of the ambient
    /// <see cref="RetrievalContext"/>, and a query without one is refused.
    /// </param>
    public PostgresHybridRetriever(
        IEmbeddingService embeddings,
        NpgsqlDataSource dataSource,
        PostgresHybridOptions? options = null,
        IRetrievalContextAccessor? contextAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        ArgumentNullException.ThrowIfNull(dataSource);

        _embeddings = embeddings;
        _options = options ?? new PostgresHybridOptions();
        _dataSource = dataSource;
        _ownsDataSource = false;
        _sql = BuildHybridSql(_options);
        _contextAccessor = contextAccessor;
    }

    public string Strategy => "hybrid-postgres";

    public async Task<IReadOnlyList<RetrievalResult>> RetrieveAsync(
        string query,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);

        // Resolve the scope BEFORE any work: with an accessor, no context means no query.
        var (sql, filterParameters) = ResolveStatement();

        var queryVec = await _embeddings.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);

        await using var command = _dataSource.CreateCommand(sql);
        // Values are bound as parameters — never string-interpolated — so the
        // query text, the embedding and the filter values cannot be used for SQL injection.
        command.Parameters.AddWithValue("embedding", FormatVectorLiteral(queryVec.Span));
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("topk", topK);
        foreach (var (name, value) in filterParameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var results = new List<RetrievalResult>(topK);
        await using var reader = await command
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        // Column order matches the SELECT list in BuildHybridSql.
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var meta = new DocumentMetadata(
                Id: reader.GetString(1),
                Silo: reader.GetString(5),
                Department: reader.GetString(6),
                Office: reader.GetString(7),
                ConfidentialityLevel: reader.GetString(8),
                DocumentType: reader.GetString(9),
                FiscalYear: reader.GetInt32(10),
                Author: reader.GetString(11),
                LastModified: DateOnly.FromDateTime(reader.GetDateTime(12)),
                Title: reader.GetString(13))
            {
                TenantId = NullableString(reader, 16),
                AccessGroup = NullableString(reader, 17),
                DocumentVersion = NullableString(reader, 18),
                IndexGeneration = NullableString(reader, 19),
            };

            var chunk = new DocumentChunk(
                ChunkId: reader.GetString(0),
                DocumentId: reader.GetString(1),
                ChunkIndex: reader.GetInt32(2),
                Text: reader.GetString(3),
                StartCharOffset: reader.GetInt32(14),
                EndCharOffset: reader.GetInt32(15),
                Metadata: meta);

            // Column 4 is the fused RRF score.
            results.Add(new RetrievalResult(chunk, reader.GetDouble(4)));
        }

        return DistinctByStorageKey(results);
    }

    /// <summary>
    /// Keeps the first (best-scored, since the statement orders by score) row of each
    /// <see cref="DocumentChunk.StorageKey"/>. The statement already keys the fusion by
    /// the storage key; this guards a table that holds the same key twice.
    /// </summary>
    internal static IReadOnlyList<RetrievalResult> DistinctByStorageKey(IEnumerable<RetrievalResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return [.. results.DistinctBy(r => r.Chunk.StorageKey)];
    }

    private static string? NullableString(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>
    /// The statement of this query: the prebuilt one without an accessor; the
    /// pinned table plus the compiled context filter with one.
    /// </summary>
    private (string Sql, IReadOnlyList<KeyValuePair<string, object>> Parameters) ResolveStatement()
    {
        if (_contextAccessor is null)
        {
            return (_sql, []);
        }

        var ctx = _contextAccessor.Current ?? throw new RetrievalContextRequiredException(DisclosureBoundary.VectorSearch);
        return BuildStatement(_options, ctx);
    }

    /// <summary>
    /// The statement a request pinned to <paramref name="ctx"/> executes: the table
    /// named by <see cref="RetrievalContext.PhysicalIndexName"/>, with
    /// <c>ctx.ToFilter()</c> compiled once per column qualifier and ANDed into the
    /// dense leg, the sparse leg and the outer select. The legs and the outer select
    /// share the same <c>@fN</c> placeholders, so one parameter list binds all three.
    /// Extracted so the executed statement is assertable without a live database.
    /// </summary>
    /// <remarks>
    /// With <see cref="PostgresHybridOptions.RowKeyColumn"/> left at its default, the
    /// fusion is keyed by the storage key (tenant, chunk id, version), so a table that
    /// holds several versions of one chunk id returns each version once, never one
    /// row per version for every fused entry.
    /// </remarks>
    /// <exception cref="ArgumentException">The pinned physical index name is over 63 bytes, so PostgreSQL would truncate it.</exception>
    /// <exception cref="NotSupportedException">The context filter uses a node the SQL compiler does not cover: the query is refused, never widened.</exception>
    internal static (string Sql, IReadOnlyList<KeyValuePair<string, object>> Parameters) BuildStatement(
        PostgresHybridOptions options,
        RetrievalContext ctx)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(ctx);
        var filter = ctx.ToFilter();
        // Throws NotSupportedException rather than dropping a clause: fail closed.
        var legs = PostgresFilterCompiler.Compile(filter, options);
        var outer = PostgresFilterCompiler.Compile(filter, options, qualifier: "t");
        // Both compilations walk the same expression, so they number the same
        // placeholders with the same values; a mismatch would bind the outer select
        // to the wrong values, so it is refused.
        if (!legs.Parameters.SequenceEqual(outer.Parameters, ParameterComparer.Instance))
        {
            throw new InvalidOperationException("The leg and outer filters bind different parameters; the query is refused.");
        }
        return (BuildHybridSql(options, ctx.PhysicalIndexName, legs.Sql, outer.Sql), legs.Parameters);
    }

    private sealed class ParameterComparer : IEqualityComparer<KeyValuePair<string, object>>
    {
        public static readonly ParameterComparer Instance = new();

        public bool Equals(KeyValuePair<string, object> x, KeyValuePair<string, object> y) =>
            string.Equals(x.Key, y.Key, StringComparison.Ordinal)
            && (Equals(x.Value, y.Value)
                || (x.Value is IEnumerable xs && y.Value is IEnumerable ys && x.Value is not string
                    && xs.Cast<object?>().SequenceEqual(ys.Cast<object?>())));

        public int GetHashCode(KeyValuePair<string, object> obj) => StringComparer.Ordinal.GetHashCode(obj.Key);
    }

    /// <summary>
    /// Builds the single RRF-in-SQL statement. Extracted and made
    /// <see langword="internal"/> so the SQL is unit-testable without a live
    /// PostgreSQL (the unit test asserts on the structural invariants — the RRF
    /// constant, the cosine operator, and the FTS functions).
    /// </summary>
    /// <param name="o">Table and column configuration.</param>
    /// <param name="tableName">The table to read; <see langword="null"/> uses <see cref="PostgresHybridOptions.TableName"/>. A pinned generation passes its physical index name.</param>
    /// <param name="legFilterSql">A predicate over unqualified columns, ANDed into both legs.</param>
    /// <param name="outerFilterSql">The same predicate over the <c>t.</c>-qualified columns, ANDed into the outer select.</param>
    /// <remarks>
    /// The CTE unions two ranked legs and fuses them by summing
    /// <c>1.0 / (60 + rank)</c> (c = 60). The dense leg ranks by the pgvector
    /// cosine-distance operator <c>&lt;=&gt;</c>; the sparse leg ranks by
    /// <c>ts_rank_cd</c> over a <c>websearch_to_tsquery</c>.
    /// <para>
    /// HONEST NOTE: <c>ts_rank_cd</c> is PostgreSQL's <em>cover-density</em>
    /// ranking. It is NOT BM25 — there is no IDF term, no TF saturation, and no
    /// document-length normalization. It rewards proximity and density of the
    /// query lexemes within the document, which is a different (and generally
    /// weaker) relevance signal than the Okapi BM25 used by
    /// <see cref="SmartDocs.Retrieval.SparseRetriever"/>. For a true BM25 sparse leg in
    /// Postgres you need an extension such as <c>pg_search</c> / ParadeDB; the
    /// built-in FTS shown here is the no-extra-extension baseline.
    /// </para>
    /// <para>
    /// The legs are joined back to the table on <see cref="PostgresHybridOptions.RowKeyColumn"/>
    /// when one is configured. Otherwise the key is the storage key (tenant, chunk id,
    /// version), carried by the legs as three separate columns (<c>key_chunk_id</c>,
    /// <c>key_tenant_id</c>, <c>key_document_version</c>). The <c>FULL OUTER JOIN</c> and the
    /// join back to the table match the chunk id by plain equality and each stamp with
    /// <c>IS NOT DISTINCT FROM</c>, so a <see langword="null"/> stamp (a pre-tenancy row)
    /// matches itself and only itself. Plain equality on the chunk-id column is what lets
    /// an index on it serve the join back (the stamp comparisons are residual filters on
    /// the rows that index returns); a join on an expression built over the columns could
    /// not use one. A table with neither a tenant nor a version column keys by the chunk
    /// id alone, as in the first edition.
    /// </para>
    /// </remarks>
    internal static string BuildHybridSql(
        PostgresHybridOptions o,
        string? tableName = null,
        string? legFilterSql = null,
        string? outerFilterSql = null)
    {
        ArgumentNullException.ThrowIfNull(o);

        // Identifiers come from configuration or from the generation registry, not
        // from user input, and are quoted.
        var table = Quote(tableName ?? o.TableName);
        var id = Quote(o.ChunkIdColumn);
        var key = RowKey(o);
        var docId = Quote(o.DocumentIdColumn);
        var idx = Quote(o.ChunkIndexColumn);
        var text = Quote(o.TextColumn);
        var emb = Quote(o.EmbeddingColumn);
        var ts = Quote(o.TsVectorColumn);
        var silo = Quote(o.SiloColumn);
        var dept = Quote(o.DepartmentColumn);
        var office = Quote(o.OfficeColumn);
        var conf = Quote(o.ConfidentialityColumn);
        var docType = Quote(o.DocumentTypeColumn);
        var fy = Quote(o.FiscalYearColumn);
        var author = Quote(o.AuthorColumn);
        var modified = Quote(o.LastModifiedColumn);
        var title = Quote(o.TitleColumn);
        var start = Quote(o.StartOffsetColumn);
        var end = Quote(o.EndOffsetColumn);
        var stamps = string.Join(", ",
            new[] { o.TenantIdColumn, o.AccessGroupColumn, o.DocumentVersionColumn, o.IndexGenerationColumn }
                .Select(c => c is null ? "NULL::text" : "t." + Quote(c)));
        var cfg = o.TextSearchConfig; // a regconfig name, e.g. 'english'

        var denseWhere = legFilterSql is null ? string.Empty : $"\n    WHERE ({legFilterSql})";
        var sparseAnd = legFilterSql is null ? string.Empty : $" AND ({legFilterSql})";
        var outerWhere = outerFilterSql is null ? string.Empty : $"\nWHERE ({outerFilterSql})";

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $@"
WITH dense AS (
    SELECT {key.Leg},
           ROW_NUMBER() OVER (ORDER BY {emb} <=> @embedding::vector) AS rank
    FROM {table}{denseWhere}
    ORDER BY {emb} <=> @embedding::vector
    LIMIT (@topk * {o.CandidateMultiplier})
),
sparse AS (
    SELECT {key.Leg},
           ROW_NUMBER() OVER (
               ORDER BY ts_rank_cd({ts}, websearch_to_tsquery('{cfg}', @query)) DESC
           ) AS rank
    FROM {table}
    WHERE {ts} @@ websearch_to_tsquery('{cfg}', @query){sparseAnd}
    LIMIT (@topk * {o.CandidateMultiplier})
),
fused AS (
    SELECT {key.Fused},
           COALESCE(1.0 / ({RrfConstant} + d.rank), 0.0)
         + COALESCE(1.0 / ({RrfConstant} + s.rank), 0.0) AS score
    FROM dense d
    FULL OUTER JOIN sparse s ON {key.LegJoin}
)
SELECT t.{id}, t.{docId}, t.{idx}, t.{text}, f.score,
       t.{silo}, t.{dept}, t.{office}, t.{conf}, t.{docType},
       t.{fy}, t.{author}, t.{modified}, t.{title}, t.{start}, t.{end},
       {stamps}
FROM fused f
JOIN {table} t ON {key.TableJoin}{outerWhere}
ORDER BY f.score DESC
LIMIT @topk;");
        return sb.ToString();
    }

    /// <summary>
    /// The row key of the fusion: the configured <see cref="PostgresHybridOptions.RowKeyColumn"/>,
    /// else the storage key built from the tenant, chunk-id and version columns, else the
    /// chunk id.
    /// </summary>
    /// <remarks>
    /// The storage key is three separate columns, never one value computed from them, so
    /// the join back to the table compares <c>t.{chunk_id}</c> by plain equality and an
    /// index on that column can serve it. The stamps compare with <c>IS NOT DISTINCT FROM</c>
    /// (a null stamp matches a null stamp). A stamp column the table does not have is
    /// selected as <c>NULL::text</c> by the legs and left out of both joins.
    /// </remarks>
    private static RowKeyShape RowKey(PostgresHybridOptions o)
    {
        if (o.RowKeyColumn is { } column)
        {
            return SingleColumn(Quote(column));
        }
        var id = Quote(o.ChunkIdColumn);
        if (o.TenantIdColumn is null && o.DocumentVersionColumn is null)
        {
            return SingleColumn(id);
        }

        var tenant = o.TenantIdColumn is null ? null : Quote(o.TenantIdColumn);
        var version = o.DocumentVersionColumn is null ? null : Quote(o.DocumentVersionColumn);
        var leg = $"{id} AS {KeyChunkId}, {tenant ?? "NULL::text"} AS {KeyTenantId}, {version ?? "NULL::text"} AS {KeyDocumentVersion}";
        var fused = string.Join(", ", new[] { KeyChunkId, KeyTenantId, KeyDocumentVersion }
            .Select(k => $"COALESCE(d.{k}, s.{k}) AS {k}"));

        var legJoin = new StringBuilder($"d.{KeyChunkId} = s.{KeyChunkId}");
        var tableJoin = new StringBuilder($"t.{id} = f.{KeyChunkId}");
        foreach (var (stamp, alias) in new[] { (tenant, KeyTenantId), (version, KeyDocumentVersion) })
        {
            if (stamp is null)
            {
                continue;
            }
            legJoin.Append(CultureInfo.InvariantCulture, $" AND d.{alias} IS NOT DISTINCT FROM s.{alias}");
            tableJoin.Append(CultureInfo.InvariantCulture, $" AND t.{stamp} IS NOT DISTINCT FROM f.{alias}");
        }
        return new RowKeyShape(leg, fused, legJoin.ToString(), tableJoin.ToString());
    }

    private static RowKeyShape SingleColumn(string column) => new(
        $"{column} AS row_key",
        "COALESCE(d.row_key, s.row_key) AS row_key",
        "d.row_key = s.row_key",
        $"t.{column} = f.row_key");

    // Output names of the storage-key parts. Fixed, unquoted lower-case aliases: they never
    // collide with a configured (quoted) column name of the outer select.
    private const string KeyChunkId = "key_chunk_id";
    private const string KeyTenantId = "key_tenant_id";
    private const string KeyDocumentVersion = "key_document_version";

    /// <summary>
    /// The SQL fragments of a row key: what each leg selects, what the fused CTE selects,
    /// the <c>FULL OUTER JOIN</c> condition between the legs, and the join back to the table.
    /// </summary>
    private readonly record struct RowKeyShape(string Leg, string Fused, string LegJoin, string TableJoin);

    /// <summary>
    /// Renders a dense vector as a pgvector text literal (<c>[v0,v1,...]</c>),
    /// bound as a parameter and cast to <c>::vector</c> in SQL. Extracted and
    /// <see langword="internal"/> for unit testing without a live database.
    /// </summary>
    internal static string FormatVectorLiteral(ReadOnlySpan<float> vector)
    {
        var sb = new StringBuilder(vector.Length * 8 + 2);
        sb.Append('[');
        for (int i = 0; i < vector.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append(vector[i].ToString("R", CultureInfo.InvariantCulture));
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>The longest identifier PostgreSQL keeps, in bytes (<c>NAMEDATALEN - 1</c>).</summary>
    internal const int MaxIdentifierBytes = 63;

    /// <summary>
    /// Quotes a SQL identifier by wrapping it in double quotes and doubling any
    /// embedded double quotes. Identifiers originate from configuration, not from
    /// user input; this is defense-in-depth, not a user-input boundary.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The identifier is over <see cref="MaxIdentifierBytes"/> UTF-8 bytes. PostgreSQL
    /// would silently truncate it and read (or create) a different table.
    /// </exception>
    internal static string Quote(string identifier)
    {
        ThrowIfIdentifierTooLong(identifier);
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>Refuses an identifier PostgreSQL would truncate.</summary>
    /// <exception cref="ArgumentException">The identifier is blank or over <see cref="MaxIdentifierBytes"/> UTF-8 bytes.</exception>
    internal static void ThrowIfIdentifierTooLong(
        string identifier,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(identifier))] string? paramName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier, paramName);
        var bytes = Encoding.UTF8.GetByteCount(identifier);
        if (bytes > MaxIdentifierBytes)
        {
            throw new ArgumentException(
                $"PostgreSQL identifier '{identifier}' is {bytes} bytes; the limit is {MaxIdentifierBytes}, and a longer name would be silently truncated.",
                paramName);
        }
    }

    /// <summary>
    /// Disposes the owned <see cref="NpgsqlDataSource"/>. When the data source was
    /// supplied by the caller (the <see cref="NpgsqlDataSource"/> ctor overload),
    /// it is left untouched.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Table and column configuration for <see cref="PostgresHybridRetriever"/>.
/// Defaults match the book's <c>chunks</c> schema (a <c>vector</c> column for
/// dense embeddings and a generated <c>tsvector</c> column for full-text search).
/// </summary>
public sealed class PostgresHybridOptions
{
    /// <summary>
    /// The table holding chunk rows when no <c>RetrievalContext</c> pins one. Default
    /// <c>chunks</c>. A pinned request reads the generation's physical index name instead.
    /// </summary>
    public string TableName { get; init; } = "chunks";

    /// <summary>The text-search configuration (regconfig) for <c>websearch_to_tsquery</c>. Default <c>english</c>.</summary>
    public string TextSearchConfig { get; init; } = "english";

    /// <summary>
    /// How many candidates each leg fetches, as a multiple of <c>topK</c>, before
    /// fusion (so fusion has headroom to reorder). Default 4.
    /// </summary>
    public int CandidateMultiplier { get; init; } = 4;

    /// <summary>The <c>chunk_id</c> column (text). Default <c>chunk_id</c>.</summary>
    public string ChunkIdColumn { get; init; } = "chunk_id";

    /// <summary>
    /// The unique row key the fused legs are joined back on. <see langword="null"/>
    /// (default) keys by the storage key built from <see cref="TenantIdColumn"/>,
    /// <see cref="ChunkIdColumn"/> and <see cref="DocumentVersionColumn"/> (the chunk id
    /// alone when neither stamp column is mapped). A table with its own unique key
    /// column (for example <c>StorageKey.ToPointKey()</c>) names it here.
    /// </summary>
    public string? RowKeyColumn { get; init; }

    /// <summary>The <c>document_id</c> column. Default <c>document_id</c>.</summary>
    public string DocumentIdColumn { get; init; } = "document_id";

    /// <summary>The zero-based chunk-index column. Default <c>chunk_index</c>.</summary>
    public string ChunkIndexColumn { get; init; } = "chunk_index";

    /// <summary>The chunk-text column. Default <c>text</c>.</summary>
    public string TextColumn { get; init; } = "text";

    /// <summary>The dense-embedding <c>vector</c> column. Default <c>embedding</c>.</summary>
    public string EmbeddingColumn { get; init; } = "embedding";

    /// <summary>The full-text <c>tsvector</c> column. Default <c>text_tsv</c>.</summary>
    public string TsVectorColumn { get; init; } = "text_tsv";

    /// <summary>The start-offset column. Default <c>start_offset</c>.</summary>
    public string StartOffsetColumn { get; init; } = "start_offset";

    /// <summary>The end-offset column. Default <c>end_offset</c>.</summary>
    public string EndOffsetColumn { get; init; } = "end_offset";

    /// <summary>The silo metadata column. Default <c>silo</c>.</summary>
    public string SiloColumn { get; init; } = "silo";

    /// <summary>The department metadata column. Default <c>department</c>.</summary>
    public string DepartmentColumn { get; init; } = "department";

    /// <summary>The office metadata column. Default <c>office</c>.</summary>
    public string OfficeColumn { get; init; } = "office";

    /// <summary>The confidentiality metadata column. Default <c>confidentiality</c>.</summary>
    public string ConfidentialityColumn { get; init; } = "confidentiality";

    /// <summary>The document-type metadata column. Default <c>document_type</c>.</summary>
    public string DocumentTypeColumn { get; init; } = "document_type";

    /// <summary>The fiscal-year metadata column. Default <c>fiscal_year</c>.</summary>
    public string FiscalYearColumn { get; init; } = "fiscal_year";

    /// <summary>The author metadata column. Default <c>author</c>.</summary>
    public string AuthorColumn { get; init; } = "author";

    /// <summary>The last-modified metadata column (a <c>date</c>). Default <c>last_modified</c>.</summary>
    public string LastModifiedColumn { get; init; } = "last_modified";

    /// <summary>The title metadata column. Default <c>title</c>.</summary>
    public string TitleColumn { get; init; } = "title";

    /// <summary>
    /// The owning-tenant stamp column (text, nullable). Default <c>tenant_id</c>.
    /// <see langword="null"/> for a table without it: the stamp reads as null, and a
    /// <c>RetrievalContext</c> query is refused, because its tenant clause cannot be compiled.
    /// </summary>
    public string? TenantIdColumn { get; init; } = "tenant_id";

    /// <summary>The ACL-group stamp column (text, nullable). Default <c>access_group</c>; <see langword="null"/> when absent.</summary>
    public string? AccessGroupColumn { get; init; } = "access_group";

    /// <summary>The document-version stamp column (text, nullable). Default <c>document_version</c>; <see langword="null"/> when absent.</summary>
    public string? DocumentVersionColumn { get; init; } = "document_version";

    /// <summary>The index-generation stamp column (text, nullable). Default <c>index_generation</c>; <see langword="null"/> when absent.</summary>
    public string? IndexGenerationColumn { get; init; } = "index_generation";
}

/// <summary>A compiled SQL predicate and the values its <c>@fN</c> placeholders bind to.</summary>
/// <param name="Sql">The predicate, e.g. <c>("tenant_id" = @f0 AND "confidentiality" = ANY(@f1))</c>.</param>
/// <param name="Parameters">Placeholder name (without <c>@</c>) and value, in order.</param>
internal sealed record PostgresSqlFilter(string Sql, IReadOnlyList<KeyValuePair<string, object>> Parameters);

/// <summary>
/// Compiles a <see cref="MetadataFilter"/> to a PostgreSQL predicate over the
/// columns of <see cref="PostgresHybridOptions"/>, with every value bound as a
/// parameter. It reads the same node family as the Qdrant and Azure AI Search
/// compilers: <c>==</c> / <c>!=</c> (null-safe, <c>IS DISTINCT FROM</c>),
/// <c>&amp;&amp;</c> / <c>||</c>, range comparisons, <c>== null</c> (<c>IS NULL</c>),
/// constant-collection <c>Contains</c> (<c>= ANY(@f)</c>), and the <c>Invoke</c>
/// nodes that <see cref="MetadataFilter.And"/> composes.
/// </summary>
/// <remarks>
/// Anything else throws <see cref="NotSupportedException"/>: in SQL there is no
/// post-filter to fall back on, so a clause is never silently dropped.
/// </remarks>
internal static class PostgresFilterCompiler
{
    /// <summary>Compile <paramref name="filter"/>; <paramref name="qualifier"/> prefixes each column (e.g. <c>t</c>).</summary>
    public static PostgresSqlFilter Compile(MetadataFilter filter, PostgresHybridOptions options, string qualifier = "")
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(options);
        var param = filter.Predicate.Parameters[0];
        var state = new State(options, qualifier.Length == 0 ? string.Empty : qualifier + ".", param);
        var sql = state.Visit(new Inliner().Visit(filter.Predicate.Body));
        return new PostgresSqlFilter(sql, state.Parameters);
    }

    private sealed class State(PostgresHybridOptions options, string prefix, ParameterExpression param)
    {
        public List<KeyValuePair<string, object>> Parameters { get; } = [];

        public string Visit(Expression node) => node.NodeType switch
        {
            ExpressionType.AndAlso => Combine((BinaryExpression)node, "AND"),
            ExpressionType.OrElse => Combine((BinaryExpression)node, "OR"),
            ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual => Comparison((BinaryExpression)node),
            ExpressionType.Call => Contains((MethodCallExpression)node),
            ExpressionType.Constant when node is ConstantExpression { Value: bool b } => b ? "TRUE" : "FALSE",
            _ => throw new NotSupportedException($"Unsupported SQL filter node {node.NodeType}: {node}."),
        };

        private string Combine(BinaryExpression bin, string op) => $"({Visit(bin.Left)} {op} {Visit(bin.Right)})";

        private string Comparison(BinaryExpression bin)
        {
            var type = bin.NodeType;
            // member <op> value, or value <op> member with the operator flipped.
            if (!(TryColumn(bin.Left, out var column) && TryValue(bin.Right, out var value)))
            {
                if (!(TryColumn(bin.Right, out column) && TryValue(bin.Left, out value)))
                {
                    throw new NotSupportedException($"Unsupported SQL comparison {bin}.");
                }
                type = Flip(type);
            }

            if (value is null)
            {
                return type switch
                {
                    ExpressionType.Equal => $"{column} IS NULL",
                    ExpressionType.NotEqual => $"{column} IS NOT NULL",
                    _ => throw new NotSupportedException($"A range comparison with null is always false: {bin}."),
                };
            }

            var placeholder = Bind(value);
            return type switch
            {
                ExpressionType.Equal => $"{column} = {placeholder}",
                // C# '!=' is true for a null column; SQL '<>' would yield NULL.
                ExpressionType.NotEqual => $"{column} IS DISTINCT FROM {placeholder}",
                ExpressionType.LessThan => $"{column} < {placeholder}",
                ExpressionType.LessThanOrEqual => $"{column} <= {placeholder}",
                ExpressionType.GreaterThan => $"{column} > {placeholder}",
                _ => $"{column} >= {placeholder}",
            };
        }

        private string Contains(MethodCallExpression call)
        {
            Expression? collection = null;
            Expression? member = null;
            if (call.Method.Name == "Contains")
            {
                if (call.Object is not null && call.Arguments.Count == 1)
                {
                    collection = call.Object;
                    member = call.Arguments[0];
                }
                else if (call.Object is null && call.Arguments.Count == 2)
                {
                    collection = call.Arguments[0];
                    member = call.Arguments[1];
                }
            }

            if (collection is not null && member is not null
                && TryColumn(member, out var column)
                && TryValue(UnwrapSpanConversion(collection), out var raw)
                && raw is IEnumerable enumerable and not string)
            {
                var values = enumerable.Cast<object?>().Where(v => v is not null).ToList();
                if (values.Count == 0)
                {
                    return "FALSE";
                }
                return values.TrueForAll(v => v is string)
                    ? $"{column} = ANY({Bind(values.Cast<string>().ToArray())})"
                    : values.TrueForAll(v => v is int)
                        ? $"{column} = ANY({Bind(values.Cast<int>().ToArray())})"
                        : throw new NotSupportedException($"Contains over {values[0]!.GetType().Name} values is not supported.");
            }
            throw new NotSupportedException($"Unsupported SQL filter call {call.Method.Name}.");
        }

        private string Bind(object value)
        {
            var name = "f" + Parameters.Count.ToString(CultureInfo.InvariantCulture);
            Parameters.Add(new KeyValuePair<string, object>(name, value));
            return "@" + name;
        }

        private bool TryColumn(Expression expr, out string column)
        {
            if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
            {
                expr = u.Operand;
            }
            if (expr is MemberExpression me && me.Expression == param)
            {
                var name = ColumnOf(me.Member.Name)
                    ?? throw new NotSupportedException($"'{me.Member.Name}' has no mapped column in PostgresHybridOptions.");
                column = prefix + PostgresHybridRetriever.Quote(name);
                return true;
            }
            column = string.Empty;
            return false;
        }

        private string? ColumnOf(string property) => property switch
        {
            nameof(DocumentMetadata.Id) => options.DocumentIdColumn,
            nameof(DocumentMetadata.Silo) => options.SiloColumn,
            nameof(DocumentMetadata.Department) => options.DepartmentColumn,
            nameof(DocumentMetadata.Office) => options.OfficeColumn,
            nameof(DocumentMetadata.ConfidentialityLevel) => options.ConfidentialityColumn,
            nameof(DocumentMetadata.DocumentType) => options.DocumentTypeColumn,
            nameof(DocumentMetadata.FiscalYear) => options.FiscalYearColumn,
            nameof(DocumentMetadata.Author) => options.AuthorColumn,
            nameof(DocumentMetadata.LastModified) => options.LastModifiedColumn,
            nameof(DocumentMetadata.Title) => options.TitleColumn,
            nameof(DocumentMetadata.TenantId) => options.TenantIdColumn,
            nameof(DocumentMetadata.AccessGroup) => options.AccessGroupColumn,
            nameof(DocumentMetadata.DocumentVersion) => options.DocumentVersionColumn,
            nameof(DocumentMetadata.IndexGeneration) => options.IndexGenerationColumn,
            _ => null,
        };

        private bool TryValue(Expression expr, out object? value)
        {
            if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
            {
                expr = u.Operand;
            }
            if (expr is ConstantExpression ce)
            {
                value = ce.Value;
                return true;
            }
            if (!References(expr))
            {
                // A captured local, a closure field or another closed-over subtree.
                value = Expression.Lambda(Expression.Convert(expr, typeof(object))).Compile().DynamicInvoke();
                return true;
            }
            value = null;
            return false;
        }

        private bool References(Expression expr)
        {
            var finder = new Finder(param);
            finder.Visit(expr);
            return finder.Found;
        }
    }

    private static Expression UnwrapSpanConversion(Expression expr)
    {
        if (expr is MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } conversion)
        {
            expr = conversion.Arguments[0];
        }
        if (expr is UnaryExpression { NodeType: ExpressionType.Convert } u)
        {
            expr = u.Operand;
        }
        return expr;
    }

    private static ExpressionType Flip(ExpressionType t) => t switch
    {
        ExpressionType.LessThan => ExpressionType.GreaterThan,
        ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
        ExpressionType.GreaterThan => ExpressionType.LessThan,
        ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
        _ => t,
    };

    /// <summary>Rewrites <c>Invoke(lambda, p)</c> into the lambda body over the outer parameter.</summary>
    private sealed class Inliner : ExpressionVisitor
    {
        private readonly Dictionary<ParameterExpression, Expression> _substitutions = [];

        protected override Expression VisitInvocation(InvocationExpression node)
        {
            if (node.Expression is not LambdaExpression lambda)
            {
                return base.VisitInvocation(node);
            }
            for (var i = 0; i < lambda.Parameters.Count && i < node.Arguments.Count; i++)
            {
                _substitutions[lambda.Parameters[i]] = Visit(node.Arguments[i]);
            }
            return Visit(lambda.Body);
        }

        protected override Expression VisitParameter(ParameterExpression node)
            => _substitutions.TryGetValue(node, out var replacement) ? replacement : node;
    }

    private sealed class Finder(ParameterExpression param) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == param;
            return base.VisitParameter(node);
        }
    }
}
