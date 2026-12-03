using System.Data;
using System.Security.Cryptography;
using Azure.Core;
using Azure.Identity;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Npgsql;

namespace Canopy.Core.Data;

public sealed class PostgresLedgerRepository : ILedgerRepository
{
    public const string OssRdbmsEntraScope = "https://ossrdbms-aad.database.windows.net/.default";
    public const long AdvisoryLockKey = 0x43414E4F50594C44L;

    public const string SchemaDdl = """
        CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS workloads (
            id TEXT PRIMARY KEY, name TEXT, sub TEXT, revision BIGINT, signature TEXT,
            team TEXT, classification TEXT, criticality TEXT, confirmed TEXT, reviewer TEXT,
            exclusions TEXT NOT NULL DEFAULT '[]'
        );
        CREATE TABLE IF NOT EXISTS resources (
            id TEXT PRIMARY KEY, workload TEXT REFERENCES workloads(id),
            name TEXT, kind TEXT, tags TEXT, posture TEXT
        );
        ALTER TABLE resources ADD COLUMN IF NOT EXISTS compute TEXT;
        CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload);
        CREATE TABLE IF NOT EXISTS audit (
            seq BIGSERIAL PRIMARY KEY, at TEXT, actor TEXT, event TEXT, workload TEXT, detail TEXT
        );
        CREATE TABLE IF NOT EXISTS deliveries (workload TEXT, cycle TEXT, at TEXT, PRIMARY KEY (workload, cycle));
        CREATE TABLE IF NOT EXISTS plans (id TEXT PRIMARY KEY, workload TEXT, revision BIGINT, created TEXT, entries TEXT);
        CREATE TABLE IF NOT EXISTS demo_tags (id TEXT PRIMARY KEY, tags TEXT);
        """;

    public static class Sql
    {
        public const string HealthCheck = "SELECT 1";
        public const string AcquireAdvisoryLock = "SELECT pg_advisory_xact_lock(@lockKey)";
        public const string InsertMetaIfMissing = "INSERT INTO meta (key, value) VALUES (@key, @value) ON CONFLICT (key) DO NOTHING";
        public const string UpsertMeta = "INSERT INTO meta (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value";
        public const string SelectMeta = SqlLedgerOps.SelectMeta;
        public const string CountWorkloads = SqlLedgerOps.CountWorkloads;
        public const string MaxAuditSeq = SqlLedgerOps.MaxAuditSeq;
        public const string InsertAudit = SqlLedgerOps.InsertAudit;
        public const string SelectAuditRows = SqlLedgerOps.SelectAuditRows;
        public const string SelectAllWorkloadIds = SqlLedgerOps.SelectAllWorkloadIds;
        public const string SelectWorkloadRow = SqlLedgerOps.SelectWorkloadRow;
        public const string SelectWorkloadMembers = SqlLedgerOps.SelectWorkloadMembers;
        public const string SelectWorkloadSignature = SqlLedgerOps.SelectWorkloadSignature;
        public const string DeleteAllResources = SqlLedgerOps.DeleteAllResources;
        public const string InsertWorkload = SqlLedgerOps.InsertWorkload;
        public const string UpdateWorkloadSignatureAndInvalidate = SqlLedgerOps.UpdateWorkloadSignatureAndInvalidate;
        public const string InsertResource = SqlLedgerOps.InsertResource;
        public const string DeleteOrphanWorkloads = SqlLedgerOps.DeleteOrphanWorkloads;
        public const string UpdateWorkloadRedirect = SqlLedgerOps.UpdateWorkloadRedirect;
        public const string UpdateWorkloadConfirm = SqlLedgerOps.UpdateWorkloadConfirm;
        public const string InsertPlan = SqlLedgerOps.InsertPlan;
        public const string SelectPlan = SqlLedgerOps.SelectPlan;
        public const string UpdateResourceTags = SqlLedgerOps.UpdateResourceTags;
        public const string UpdateWorkloadSignature = SqlLedgerOps.UpdateWorkloadSignature;
        public const string CountDelivery = SqlLedgerOps.CountDelivery;
        public const string InsertDelivery = SqlLedgerOps.InsertDelivery;
        public const string UpsertDemoTagsIfMissing = "INSERT INTO demo_tags (id, tags) VALUES (@id, @tags) ON CONFLICT (id) DO NOTHING";
        public const string SelectDemoTags = SqlLedgerOps.SelectDemoTags;
        public const string UpdateDemoTags = SqlLedgerOps.UpdateDemoTags;
    }

    private static readonly SqlDialect Dialect = new(Sql.InsertMetaIfMissing, Sql.UpsertMeta, Sql.UpsertDemoTagsIfMissing);
    private sealed record AmbientContext(NpgsqlConnection Connection, NpgsqlTransaction Transaction);

    private readonly NpgsqlDataSource _dataSource;
    private readonly AsyncLocal<AmbientContext?> _ambient = new();
    private bool _disposed;

    public PostgresLedgerRepository(
        string connectionString,
        bool useManagedIdentity = false,
        string? managedIdentityClientId = null,
        Func<CancellationToken, ValueTask<string>>? tokenProvider = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("PostgreSQL connection string is required", nameof(connectionString));

        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        UseManagedIdentity = useManagedIdentity;
        ManagedIdentityClientId = managedIdentityClientId;

        if (useManagedIdentity) { csb.Password = null; csb.Passfile = null; }

        var builder = new NpgsqlDataSourceBuilder(csb.ConnectionString);
        if (useManagedIdentity)
        {
            var provider = tokenProvider ?? CreateEntraTokenProvider(managedIdentityClientId);
            builder.UsePeriodicPasswordProvider(async (_, ct) => await provider(ct).ConfigureAwait(false),
                TimeSpan.FromMinutes(55), TimeSpan.FromSeconds(10));
        }

        _dataSource = builder.Build();
    }

    public string ProviderName => "postgres";
    public bool UseManagedIdentity { get; }
    public string? ManagedIdentityClientId { get; }

    private T WithConn<T>(Func<NpgsqlConnection, NpgsqlTransaction?, T> fn)
    {
        if (_ambient.Value is { } amb) return fn(amb.Connection, amb.Transaction);
        using var conn = _dataSource.OpenConnection();
        return fn(conn, null);
    }

    public void Initialise(CanopyConfig cfg)
    {
        using (var conn = _dataSource.OpenConnection()) SqlLedgerOps.Exec(conn, null, SchemaDdl);
        var realm = $"{cfg.Mode}:{cfg.TenantId ?? "local"}";
        RunInTransaction(tx =>
        {
            ((SqlLedgerTransaction)tx).InsertMetaIfMissing("realm", realm);
            if (!string.Equals(tx.GetMeta("realm"), realm, StringComparison.Ordinal))
                throw new ArgumentException("Database belongs to another tenant or mode");
        });
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = Sql.HealthCheck;
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is { } r && Convert.ToInt64(r) == 1L;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public string GetOrCreateSessionKey() => RunInTransaction(tx =>
    {
        ((SqlLedgerTransaction)tx).InsertMetaIfMissing("session_key", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        return tx.GetMeta("session_key") ?? throw new InvalidOperationException("Session key missing");
    });

    public long GetWorkloadCount() => WithConn((c, t) => SqlLedgerOps.Scalar<long>(c, t, Sql.CountWorkloads));
    public string? GetMeta(string key) => WithConn((c, t) => SqlLedgerOps.Scalar<string>(c, t, Sql.SelectMeta, ("@key", key)));
    public Dictionary<string, string> GetMetaByPrefix(string prefix) => WithConn((c, t) => SqlLedgerOps.ReadMetaByPrefix(c, t, prefix));
    public HashSet<(string Workload, string Cycle)> GetAllDeliveries() => WithConn((c, t) => SqlLedgerOps.ReadAllDeliveries(c, t));
    public long GetMaxAuditSeq() => WithConn((c, t) => SqlLedgerOps.Scalar<long>(c, t, Sql.MaxAuditSeq));
    public List<AuditEntry> GetAuditRows(long before, int limit = 100) => WithConn((c, t) => SqlLedgerOps.ReadAuditRows(c, t, before, limit));
    public List<string> GetAllWorkloadIdsOrderedByName() => WithConn((c, t) => SqlLedgerOps.ReadAllWorkloadIds(c, t));
    public WorkloadRow? GetWorkloadRow(string wid) => WithConn((c, t) => SqlLedgerOps.ReadWorkloadRow(c, t, wid));
    public List<ResourceRecord> GetWorkloadMembers(string wid) => WithConn((c, t) => SqlLedgerOps.ReadWorkloadMembers(c, t, wid));
    public List<(WorkloadRow Workload, List<ResourceRecord> Members)> GetAllWorkloadsWithMembers() =>
        WithConn((c, t) => SqlLedgerOps.ReadAllWorkloadsWithMembers(c, t));
    public PlanRow? GetPlan(string pid) => WithConn((c, t) => SqlLedgerOps.ReadPlan(c, t, pid));

    public Task RunInTransactionAsync(Func<ILedgerTransaction, Task> action, CancellationToken ct = default) =>
        RunInTransactionAsync<int>(async tx => { await action(tx).ConfigureAwait(false); return 0; }, ct);

    public async Task<T> RunInTransactionAsync<T>(Func<ILedgerTransaction, Task<T>> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var npgTx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        var prev = _ambient.Value;
        _ambient.Value = new AmbientContext(conn, npgTx);
        try
        {
            await using (var lockCmd = SqlLedgerOps.CreateCmd(conn, npgTx, Sql.AcquireAdvisoryLock, ("@lockKey", AdvisoryLockKey)))
                await lockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            var result = await action(new SqlLedgerTransaction(conn, npgTx, Dialect)).ConfigureAwait(false);
            await npgTx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            try { await npgTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
        finally { _ambient.Value = prev; }
    }

    public T RunInTransaction<T>(Func<ILedgerTransaction, T> action)
    {
        using var conn = _dataSource.OpenConnection();
        using var npgTx = conn.BeginTransaction(IsolationLevel.Serializable);
        var prev = _ambient.Value;
        _ambient.Value = new AmbientContext(conn, npgTx);
        try
        {
            SqlLedgerOps.Exec(conn, npgTx, Sql.AcquireAdvisoryLock, ("@lockKey", AdvisoryLockKey));
            var result = action(new SqlLedgerTransaction(conn, npgTx, Dialect));
            npgTx.Commit();
            return result;
        }
        catch
        {
            try { npgTx.Rollback(); } catch { }
            throw;
        }
        finally { _ambient.Value = prev; }
    }

    public void RunInTransaction(Action<ILedgerTransaction> action) => RunInTransaction(tx => { action(tx); return 0; });

    public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson) =>
        WithConn((c, t) => SqlLedgerOps.Exec(c, t, Sql.UpsertDemoTagsIfMissing, ("@id", resourceId), ("@tags", tagsJson)));
    public string? GetDemoTags(string resourceId) =>
        WithConn((c, t) => SqlLedgerOps.Scalar<string>(c, t, Sql.SelectDemoTags, ("@id", resourceId)));
    public void UpdateDemoTags(string resourceId, string tagsJson) =>
        WithConn((c, t) => SqlLedgerOps.Exec(c, t, Sql.UpdateDemoTags, ("@tags", tagsJson), ("@id", resourceId)));

    public void Dispose()
    {
        if (!_disposed) { _disposed = true; _dataSource.Dispose(); }
    }

    private static Func<CancellationToken, ValueTask<string>> CreateEntraTokenProvider(string? managedIdentityClientId)
    {
        TokenCredential cred = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new DefaultAzureCredential() : new ManagedIdentityCredential(managedIdentityClientId);
        return async ct => (await cred.GetTokenAsync(new TokenRequestContext([OssRdbmsEntraScope]), ct).ConfigureAwait(false)).Token;
    }
}
