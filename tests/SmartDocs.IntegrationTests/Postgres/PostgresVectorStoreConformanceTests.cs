using Npgsql;
using SmartDocs.Core.Abstractions;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.IntegrationTests.Postgres;

/// <summary>
/// The shared storage-key conformance cases, run against a live PostgreSQL with pgvector.
/// Gated behind <c>RUN_POSTGRES_INTEGRATION=1</c> plus <c>POSTGRES_CONNECTION_STRING</c>;
/// the database must allow <c>CREATE EXTENSION vector</c>. Each case gets its own
/// throwaway table, dropped at the end.
/// </summary>
[Trait("Category", "RealPostgres")]
public sealed class PostgresVectorStoreConformanceTests : VectorStoreConformance, IAsyncDisposable
{
    private const string GateVar = "RUN_POSTGRES_INTEGRATION";
    private const string HowToRun = "set POSTGRES_CONNECTION_STRING to a PostgreSQL with pgvector you may create tables in";

    private NpgsqlDataSource? _dataSource;

    private NpgsqlDataSource DataSource
    {
        get
        {
            if (_dataSource is null)
            {
                var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
                Assert.False(string.IsNullOrWhiteSpace(connectionString), "POSTGRES_CONNECTION_STRING must be set when the gate is on.");
                _dataSource = NpgsqlDataSource.Create(connectionString!);
            }
            return _dataSource;
        }
    }

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        var store = new PostgresVectorStore(DataSource, $"sd_conformance_{Guid.NewGuid():N}"[..28], Dimensions);
        await store.EnsureCollectionExistsAsync();
        return store;
    }

    protected override async Task DisposeStoreAsync(IVectorStore store)
    {
        try
        {
            await using var drop = DataSource.CreateCommand($"DROP TABLE IF EXISTS \"{store.CollectionName}\"");
            await drop.ExecuteNonQueryAsync();
        }
        catch
        {
            // best-effort cleanup
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Two_versions_of_one_chunk_both_survive() => TwoVersionsOfOneChunkBothSurvive();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Two_tenants_with_the_same_document_id_both_survive() => TwoTenantsWithTheSameDocumentIdBothSurvive();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Delete_by_storage_key_removes_exactly_one_row() => DeleteByStorageKeyRemovesExactlyOneRow();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Delete_by_chunk_id_leaves_stamped_rows() => DeleteByChunkIdLeavesStampedRows();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Tenant_prefilter_draws_top_k_from_the_tenant() => TenantPrefilterDrawsTopKFromTheTenant();

    [RequiresEnvFact(GateVar, HowToRun)]
    public Task Stamps_round_trip() => StampsRoundTrip();
}
