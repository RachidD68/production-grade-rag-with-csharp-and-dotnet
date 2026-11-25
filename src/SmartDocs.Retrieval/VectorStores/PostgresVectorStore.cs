using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using SmartDocs.Core.Abstractions;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// An <see cref="IVectorStore"/> over one PostgreSQL table with the <c>pgvector</c>
/// extension: the table the reindex tool creates per index generation and
/// <see cref="PostgresHybridRetriever"/> reads once a request is pinned to it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Schema.</b> One row per <see cref="StorageKey"/>: <c>row_key</c> (the key's
/// <see cref="StorageKey.ToPointKey"/>, the primary key), the columns of
/// <see cref="PostgresHybridOptions"/> with their default names (chunk, offsets,
/// metadata, the four stamps), an <c>embedding vector(n)</c>, a generated
/// <c>text_tsv tsvector</c> over the text, and the evidence columns <c>provenance</c>,
/// <c>page_number</c>, <c>section_path</c> and <c>region</c>. Indexes: HNSW on the
/// embedding with the operator class of the distance (<c>vector_cosine_ops</c>,
/// <c>vector_ip_ops</c>, <c>vector_l2_ops</c>), GIN on <c>text_tsv</c>, b-tree on
/// <c>chunk_id</c> (the hybrid statement joins back on it) and on <c>tenant_id</c>.
/// Index names are derived from a digest of the table name, so a 63-byte table name
/// still yields valid index names.
/// </para>
/// <para>
/// <see cref="SearchAsync"/> ranks by the pgvector distance operator of the
/// configured distance and compiles the <see cref="MetadataFilter"/> into bound SQL
/// parameters (the same compiler as the hybrid retriever): a filter it cannot compile
/// throws <see cref="NotSupportedException"/>, never a wider query. The score is
/// <c>1 - d</c> for cosine, the inner product for <c>dot</c> and <c>1 / (1 + d)</c>
/// for <c>euclid</c>, so a higher score is always closer.
/// </para>
/// <para>
/// <see cref="ScrollAsync"/> reads every row a filter matches in <c>row_key</c> order
/// (keyset pages), which the erasure verification uses to see every row, not one
/// search page.
/// </para>
/// </remarks>
public sealed class PostgresVectorStore : IVectorStore, IVectorStoreScroll
{
    private const int ScrollPageSize = 500;

    private static readonly PostgresHybridOptions Columns = new();

    private readonly NpgsqlDataSource _dataSource;
    private readonly int _dimensions;
    private readonly string _distance;

    /// <param name="dataSource">The Npgsql data source (caller-owned).</param>
    /// <param name="tableName">The table; at most 63 bytes.</param>
    /// <param name="dimensions">The embedding width.</param>
    /// <param name="distance"><c>cosine</c>, <c>dot</c> or <c>euclid</c>.</param>
    /// <exception cref="ArgumentException">The table name is over 63 bytes, or the distance is unknown.</exception>
    public PostgresVectorStore(NpgsqlDataSource dataSource, string tableName, int dimensions, string distance = "cosine")
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        PostgresHybridRetriever.ThrowIfIdentifierTooLong(tableName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dimensions);
        _ = OperatorOf(distance);
        _dataSource = dataSource;
        _dimensions = dimensions;
        _distance = distance;
        CollectionName = tableName;
    }

    /// <inheritdoc />
    public string CollectionName { get; }

    /// <inheritdoc />
    /// <remarks>Creates the <c>vector</c> extension, the table and its four indexes when they are missing.</remarks>
    public async Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        await using var batch = _dataSource.CreateBatch();
        foreach (var sql in CreateStatements(CollectionName, _dimensions, _distance))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(sql));
        }
        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>An insert, or an update of every column, keyed by <c>row_key</c>.</remarks>
    public async Task UpsertAsync(IEnumerable<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var upsert = UpsertSql(CollectionName);
        await using var batch = _dataSource.CreateBatch();
        foreach (var chunk in chunks)
        {
            if (chunk.Vector.Length != _dimensions)
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Chunk '{chunk.Chunk.ChunkId}' has {chunk.Vector.Length} dimensions; the table holds {_dimensions}."),
                    nameof(chunks));
            }
            var command = new NpgsqlBatchCommand(upsert);
            foreach (var (name, value) in RowOf(chunk))
            {
                command.Parameters.Add(value is null
                    ? new NpgsqlParameter(name, name == "page_number" ? NpgsqlDbType.Integer : NpgsqlDbType.Text) { Value = DBNull.Value }
                    : new NpgsqlParameter(name, value));
            }
            batch.BatchCommands.Add(command);
        }
        if (batch.BatchCommands.Count == 0)
        {
            return;
        }
        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryVector,
        int topK,
        MetadataFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK);
        var compiled = filter is null ? null : PostgresFilterCompiler.Compile(filter, Columns);
        await using var command = _dataSource.CreateCommand(SearchSql(CollectionName, _distance, compiled?.Sql));
        command.Parameters.AddWithValue("embedding", PostgresHybridRetriever.FormatVectorLiteral(queryVector.Span));
        command.Parameters.AddWithValue("topk", topK);
        foreach (var (name, value) in compiled?.Parameters ?? [])
        {
            command.Parameters.AddWithValue(name, value);
        }
        var results = new List<RetrievalResult>(topK);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new RetrievalResult(ReadChunk(reader), ScoreOf(_distance, reader.GetDouble(SelectColumns.Length))));
        }
        return results;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DocumentChunk> ScrollAsync(
        MetadataFilter? filter = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var compiled = filter is null ? null : PostgresFilterCompiler.Compile(filter, Columns);
        string? after = null;
        while (true)
        {
            await using var command = _dataSource.CreateCommand(ScrollSql(CollectionName, compiled?.Sql, after is not null));
            command.Parameters.AddWithValue("page", ScrollPageSize);
            if (after is not null)
            {
                command.Parameters.AddWithValue("after", after);
            }
            foreach (var (name, value) in compiled?.Parameters ?? [])
            {
                command.Parameters.AddWithValue(name, value);
            }
            var count = 0;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    count++;
                    after = reader.GetString(SelectColumns.Length);
                    yield return ReadChunk(reader);
                }
            }
            if (count < ScrollPageSize)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Unstamped rows only: the row key of <c>StorageKey.Unstamped(chunkId)</c> is the chunk id.</remarks>
    public Task DeleteAsync(IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        return DeleteRowsAsync([.. chunkIds.Select(id => StorageKey.Unstamped(id).ToPointKey())], cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteByStorageKeyAsync(IEnumerable<StorageKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return DeleteRowsAsync([.. keys.Select(k => k.ToPointKey())], cancellationToken);
    }

    private async Task DeleteRowsAsync(string[] rowKeys, CancellationToken cancellationToken)
    {
        if (rowKeys.Length == 0)
        {
            return;
        }
        await using var command = _dataSource.CreateCommand(
            $"DELETE FROM {Q(CollectionName)} WHERE {Q(RowKeyColumn)} = ANY(@keys)");
        command.Parameters.AddWithValue("keys", rowKeys);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The name of the primary-key column, the <see cref="StorageKey.ToPointKey"/> of each row.</summary>
    public const string RowKeyColumn = "row_key";

    // Column order of every SELECT; ReadChunk reads by these ordinals.
    private static readonly string[] SelectColumns =
    [
        "chunk_id", "document_id", "chunk_index", "text", "start_offset", "end_offset",
        "silo", "department", "office", "confidentiality", "document_type", "fiscal_year", "author", "last_modified", "title",
        "tenant_id", "access_group", "document_version", "index_generation",
        "provenance", "page_number", "section_path", "region",
    ];

    private static DocumentChunk ReadChunk(NpgsqlDataReader reader)
    {
        var metadata = new DocumentMetadata(
            Id: reader.GetString(1),
            Silo: reader.GetString(6),
            Department: reader.GetString(7),
            Office: reader.GetString(8),
            ConfidentialityLevel: reader.GetString(9),
            DocumentType: reader.GetString(10),
            FiscalYear: reader.GetInt32(11),
            Author: reader.GetString(12),
            LastModified: DateOnly.FromDateTime(reader.GetDateTime(13)),
            Title: reader.GetString(14))
        {
            TenantId = NullableString(reader, 15),
            AccessGroup = NullableString(reader, 16),
            DocumentVersion = NullableString(reader, 17),
            IndexGeneration = NullableString(reader, 18),
        };
        var start = reader.GetInt32(4);
        var end = reader.GetInt32(5);
        int? page = reader.IsDBNull(20) ? null : reader.GetInt32(20);
        var section = NullableString(reader, 21);
        var region = ParseRegion(NullableString(reader, 22));
        return new DocumentChunk(reader.GetString(0), metadata.Id, reader.GetInt32(2), reader.GetString(3), start, end, metadata)
        {
            Provenance = NullableString(reader, 19),
            Locator = page is null && section is null && region is null ? null : new EvidenceLocator(start, end, page, region, section),
        };
    }

    private static string? NullableString(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>The bound values of one row, by parameter name; a <see langword="null"/> value is SQL NULL.</summary>
    internal static IReadOnlyList<(string Name, object? Value)> RowOf(EmbeddedChunk embedded)
    {
        ArgumentNullException.ThrowIfNull(embedded);
        var c = embedded.Chunk;
        var m = c.Metadata;
        var locator = c.Locator;
        return
        [
            ("row_key", c.StorageKey.ToPointKey()),
            ("chunk_id", c.ChunkId),
            ("document_id", c.DocumentId),
            ("chunk_index", c.ChunkIndex),
            ("text", c.Text),
            ("embedding", PostgresHybridRetriever.FormatVectorLiteral(embedded.Vector.Span)),
            ("start_offset", c.StartCharOffset),
            ("end_offset", c.EndCharOffset),
            ("silo", m.Silo),
            ("department", m.Department),
            ("office", m.Office),
            ("confidentiality", m.ConfidentialityLevel),
            ("document_type", m.DocumentType),
            ("fiscal_year", m.FiscalYear),
            ("author", m.Author),
            ("last_modified", m.LastModified),
            ("title", m.Title),
            ("tenant_id", m.TenantId),
            ("access_group", m.AccessGroup),
            ("document_version", m.DocumentVersion),
            ("index_generation", m.IndexGeneration),
            ("provenance", c.Provenance),
            ("page_number", locator?.PageNumber),
            ("section_path", locator?.SectionPath),
            ("region", FormatRegion(locator?.Region)),
        ];
    }

    private static string? FormatRegion(RegionBox? region) => region is null
        ? null
        : string.Create(CultureInfo.InvariantCulture, $"{region.X:R},{region.Y:R},{region.Width:R},{region.Height:R}");

    private static RegionBox? ParseRegion(string? text)
    {
        if (text is null)
        {
            return null;
        }
        var parts = text.Split(',');
        if (parts.Length != 4)
        {
            throw new InvalidDataException($"The region column holds '{text}', not x,y,width,height.");
        }
        double P(int i) => double.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
        return new RegionBox(P(0), P(1), P(2), P(3));
    }

    /// <summary>The DDL of a generation table: the extension, the table and its indexes, each idempotent.</summary>
    /// <exception cref="ArgumentException">The distance is unknown, or the table name is over 63 bytes.</exception>
    internal static IReadOnlyList<string> CreateStatements(string table, int dimensions, string distance)
    {
        var opsClass = OperatorClassOf(distance);
        var t = Q(table);
        var digest = Digest(table);
        return
        [
            "CREATE EXTENSION IF NOT EXISTS vector",
            string.Create(CultureInfo.InvariantCulture, $"""
                CREATE TABLE IF NOT EXISTS {t} (
                    {Q(RowKeyColumn)} text PRIMARY KEY,
                    "chunk_id" text NOT NULL,
                    "document_id" text NOT NULL,
                    "chunk_index" integer NOT NULL,
                    "text" text NOT NULL,
                    "embedding" vector({dimensions}) NOT NULL,
                    "text_tsv" tsvector GENERATED ALWAYS AS (to_tsvector('{Columns.TextSearchConfig}', "text")) STORED,
                    "start_offset" integer NOT NULL,
                    "end_offset" integer NOT NULL,
                    "silo" text NOT NULL,
                    "department" text NOT NULL,
                    "office" text NOT NULL,
                    "confidentiality" text NOT NULL,
                    "document_type" text NOT NULL,
                    "fiscal_year" integer NOT NULL,
                    "author" text NOT NULL,
                    "last_modified" date NOT NULL,
                    "title" text NOT NULL,
                    "tenant_id" text NULL,
                    "access_group" text NULL,
                    "document_version" text NULL,
                    "index_generation" text NULL,
                    "provenance" text NULL,
                    "page_number" integer NULL,
                    "section_path" text NULL,
                    "region" text NULL
                )
                """),
            $"CREATE INDEX IF NOT EXISTS {Q($"ix_{digest}_hnsw")} ON {t} USING hnsw (\"embedding\" {opsClass})",
            $"CREATE INDEX IF NOT EXISTS {Q($"ix_{digest}_tsv")} ON {t} USING gin (\"text_tsv\")",
            $"CREATE INDEX IF NOT EXISTS {Q($"ix_{digest}_chunk")} ON {t} (\"chunk_id\")",
            $"CREATE INDEX IF NOT EXISTS {Q($"ix_{digest}_tenant")} ON {t} (\"tenant_id\")",
        ];
    }

    /// <summary>The upsert of one row.</summary>
    internal static string UpsertSql(string table)
    {
        var columns = new[] { RowKeyColumn }.Concat(SelectColumns.Take(4)).Append("embedding").Concat(SelectColumns.Skip(4)).ToArray();
        var values = columns.Select(c => c == "embedding" ? "@embedding::vector" : "@" + c);
        var updates = columns.Where(c => c != RowKeyColumn).Select(c => $"{Q(c)} = EXCLUDED.{Q(c)}");
        return $"INSERT INTO {Q(table)} ({string.Join(", ", columns.Select(Q))}) VALUES ({string.Join(", ", values)}) "
            + $"ON CONFLICT ({Q(RowKeyColumn)}) DO UPDATE SET {string.Join(", ", updates)}";
    }

    /// <summary>The nearest-neighbor query; the distance is the last selected column.</summary>
    internal static string SearchSql(string table, string distance, string? filterSql)
    {
        var op = OperatorOf(distance);
        var where = filterSql is null ? string.Empty : $" WHERE ({filterSql})";
        return $"SELECT {string.Join(", ", SelectColumns.Select(Q))}, \"embedding\" {op} @embedding::vector AS distance "
            + $"FROM {Q(table)}{where} ORDER BY \"embedding\" {op} @embedding::vector LIMIT @topk";
    }

    /// <summary>One keyset page of a scroll; the row key is the last selected column.</summary>
    internal static string ScrollSql(string table, string? filterSql, bool hasCursor)
    {
        var clauses = new List<string>();
        if (filterSql is not null)
        {
            clauses.Add($"({filterSql})");
        }
        if (hasCursor)
        {
            clauses.Add($"{Q(RowKeyColumn)} COLLATE \"C\" > @after");
        }
        var where = clauses.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", clauses);
        return $"SELECT {string.Join(", ", SelectColumns.Select(Q))}, {Q(RowKeyColumn)} FROM {Q(table)}{where} "
            + $"ORDER BY {Q(RowKeyColumn)} COLLATE \"C\" LIMIT @page";
    }

    /// <summary>The pgvector distance operator of a SmartDocs distance name.</summary>
    /// <exception cref="ArgumentException">The distance is not <c>cosine</c>, <c>dot</c> or <c>euclid</c>.</exception>
    internal static string OperatorOf(string distance) => distance switch
    {
        "cosine" => "<=>",
        "dot" => "<#>",
        "euclid" => "<->",
        _ => throw new ArgumentException($"Unknown embedding distance '{distance}'; expected 'cosine', 'dot' or 'euclid'.", nameof(distance)),
    };

    /// <summary>The HNSW operator class of a SmartDocs distance name.</summary>
    internal static string OperatorClassOf(string distance) => distance switch
    {
        "cosine" => "vector_cosine_ops",
        "dot" => "vector_ip_ops",
        "euclid" => "vector_l2_ops",
        _ => throw new ArgumentException($"Unknown embedding distance '{distance}'; expected 'cosine', 'dot' or 'euclid'.", nameof(distance)),
    };

    /// <summary>A higher-is-closer score from a pgvector distance.</summary>
    internal static double ScoreOf(string distance, double d) => distance switch
    {
        "cosine" => 1 - d,
        "dot" => -d,     // <#> is the negative inner product
        _ => 1 / (1 + d),
    };

    // 16 hex characters of SHA-256: index names stay under 63 bytes whatever the table name.
    private static string Digest(string table) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(table)))[..16];

    private static string Q(string identifier) => PostgresHybridRetriever.Quote(identifier);
}
