using System.Globalization;
using Npgsql;
using SmartDocs.Core.Generations;
using SmartDocs.Retrieval.Hybrid;

namespace SmartDocs.Retrieval.Generations;

/// <summary>
/// The active-generation pointer as one PostgreSQL row, moved with a true
/// compare-and-swap on a revision counter. The table is
/// <c>smartdocs_active_generation(name text primary key, generation_id text,
/// physical_index text, revision bigint)</c>; one row per pointer name.
/// </summary>
/// <remarks>
/// <para>
/// A move is <c>UPDATE … SET generation_id, physical_index, revision = revision + 1
/// WHERE name = @name AND revision = @expected</c>: exactly one affected row means
/// the swap won; zero means another writer moved the pointer first. The first
/// publish is <c>INSERT … ON CONFLICT (name) DO NOTHING</c>, so two first writers
/// cannot both win. <see cref="ActiveGeneration.Revision"/> is the counter as text.
/// </para>
/// <para>
/// The generation's physical index is the table that <see cref="PostgresHybridRetriever"/>
/// reads once a request is pinned to it; <see cref="PostgresGenerationIndexProvisioner"/>
/// creates and drops it, and refuses to drop a table this pointer still names.
/// </para>
/// </remarks>
public sealed class PostgresGenerationPointer : IActiveGenerationPointer, IAsyncDisposable
{
    /// <summary>The default pointer table, <c>smartdocs_active_generation</c>.</summary>
    public const string DefaultTableName = "smartdocs_active_generation";

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly string _table;

    /// <param name="dataSource">The Npgsql data source.</param>
    /// <param name="name">The pointer row's name, e.g. the logical index <c>smartdocs</c>.</param>
    /// <param name="tableName">The pointer table. Default <see cref="DefaultTableName"/>.</param>
    /// <param name="ownsDataSource">True when <see cref="DisposeAsync"/> should dispose <paramref name="dataSource"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="tableName"/> is over 63 bytes, so PostgreSQL would truncate it.</exception>
    public PostgresGenerationPointer(
        NpgsqlDataSource dataSource,
        string name,
        string tableName = DefaultTableName,
        bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        PostgresHybridRetriever.ThrowIfIdentifierTooLong(tableName);
        _dataSource = dataSource;
        _ownsDataSource = ownsDataSource;
        _table = tableName;
        Name = name;
    }

    /// <summary>The pointer row's name.</summary>
    public string Name { get; }

    /// <inheritdoc />
    public string Kind => "postgres-row";

    /// <summary>Creates the pointer table if it does not exist (idempotent).</summary>
    public async Task EnsureTableExistsAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand(CreateTableSql(_table));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ActiveGeneration?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _dataSource.CreateCommand(ReadSql(_table));
        command.Parameters.AddWithValue("name", Name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        return new ActiveGeneration(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2).ToString(CultureInfo.InvariantCulture));
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// <paramref name="next"/>'s physical index is over 63 bytes: the table the
    /// retriever would read is not the one PostgreSQL holds, so it is never published.
    /// </exception>
    public async ValueTask<bool> TryCompareAndSwapAsync(
        ActiveGeneration? expected,
        IndexGeneration next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        PostgresHybridRetriever.ThrowIfIdentifierTooLong(next.PhysicalIndexName, nameof(next));

        string sql;
        long expectedRevision = 0;
        if (expected is null)
        {
            sql = InsertSql(_table);
        }
        else if (long.TryParse(expected.Value.Revision, NumberStyles.None, CultureInfo.InvariantCulture, out expectedRevision))
        {
            sql = UpdateSql(_table);
        }
        else
        {
            // Not a revision this pointer ever issued (an ETag, an alias target...):
            // the pointer cannot be at it.
            return false;
        }

        await using var command = _dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("name", Name);
        command.Parameters.AddWithValue("generation_id", next.Id);
        command.Parameters.AddWithValue("physical_index", next.PhysicalIndexName);
        if (expected is not null)
        {
            command.Parameters.AddWithValue("expected", expectedRevision);
        }
        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    /// <summary>Disposes the data source when this pointer owns it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The pointer table DDL.</summary>
    internal static string CreateTableSql(string table) =>
        $"CREATE TABLE IF NOT EXISTS {Q(table)} ({Q("name")} text PRIMARY KEY, {Q("generation_id")} text NOT NULL, "
        + $"{Q("physical_index")} text NOT NULL, {Q("revision")} bigint NOT NULL)";

    /// <summary>Reads the pointer row.</summary>
    internal static string ReadSql(string table) =>
        $"SELECT {Q("generation_id")}, {Q("physical_index")}, {Q("revision")} FROM {Q(table)} WHERE {Q("name")} = @name";

    /// <summary>The first publish: insert, or nothing when the row already exists.</summary>
    internal static string InsertSql(string table) =>
        $"INSERT INTO {Q(table)} ({Q("name")}, {Q("generation_id")}, {Q("physical_index")}, {Q("revision")}) "
        + $"VALUES (@name, @generation_id, @physical_index, 1) ON CONFLICT ({Q("name")}) DO NOTHING";

    /// <summary>The compare-and-swap: one affected row only when the revision is the expected one.</summary>
    internal static string UpdateSql(string table) =>
        $"UPDATE {Q(table)} SET {Q("generation_id")} = @generation_id, {Q("physical_index")} = @physical_index, "
        + $"{Q("revision")} = {Q("revision")} + 1 WHERE {Q("name")} = @name AND {Q("revision")} = @expected";

    private static string Q(string identifier) => PostgresHybridRetriever.Quote(identifier);
}
