using Canopy.Core.Config;
using Canopy.Core.Domain;
using Microsoft.Data.Sqlite;

namespace Canopy.Core.Data;

public sealed class SqliteLedgerRepository : ILedgerRepository
{
    private static readonly SqlDialect Dialect = new(
        "INSERT OR IGNORE INTO meta (key, value) VALUES (@key, @value)",
        "INSERT OR REPLACE INTO meta (key, value) VALUES (@key, @value)",
        "INSERT OR IGNORE INTO demo_tags (id, tags) VALUES (@id, @tags)");

    private readonly LedgerDatabase _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _conn;
    private long _workloadWriteGen;
    private long _writeGen;

    public SqliteLedgerRepository(string dbPath) : this(new LedgerDatabase(dbPath)) { }
    public SqliteLedgerRepository(LedgerDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    public string ProviderName => "sqlite";
    public LedgerDatabase Database => _database;

    private SqliteConnection EnsureConn() => _conn ??= _database.Connect();

    private T WithConn<T>(Func<SqliteConnection, T> fn)
    {
        if (_database.AmbientConnection is { } ambient) return fn(ambient);
        _gate.Wait();
        try { return fn(EnsureConn()); }
        finally { _gate.Release(); }
    }

    public void Initialise(CanopyConfig cfg)
    {
        _database.Initialise(cfg);
        Interlocked.Increment(ref _workloadWriteGen);
        Interlocked.Increment(ref _writeGen);
    }

    public Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var conn = _database.Connect();
            return Task.FromResult(LedgerDatabase.ExecuteScalar<long>(conn, "SELECT 1") == 1);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Task.FromResult(false);
        }
    }

    public string GetOrCreateSessionKey() => _database.GetOrCreateSessionKey();
    public long GetWorkloadCount() => WithConn(c => SqlLedgerOps.Scalar<long>(c, null, SqlLedgerOps.CountWorkloads));
    public string? GetMeta(string key) => WithConn(c => SqlLedgerOps.Scalar<string>(c, null, SqlLedgerOps.SelectMeta, ("@key", key)));
    public Dictionary<string, string> GetMetaByPrefix(string prefix) => WithConn(c => SqlLedgerOps.ReadMetaByPrefix(c, null, prefix));
    public HashSet<(string Workload, string Cycle)> GetAllDeliveries() => WithConn(c => SqlLedgerOps.ReadAllDeliveries(c, null));
    public long GetMaxAuditSeq() => WithConn(c => SqlLedgerOps.Scalar<long>(c, null, SqlLedgerOps.MaxAuditSeq));
    public List<AuditEntry> GetAuditRows(long before, int limit = 100) => WithConn(c => SqlLedgerOps.ReadAuditRows(c, null, before, limit));
    public List<string> GetAllWorkloadIdsOrderedByName() => WithConn(c => SqlLedgerOps.ReadAllWorkloadIds(c, null));
    public WorkloadRow? GetWorkloadRow(string wid) => WithConn(c => SqlLedgerOps.ReadWorkloadRow(c, null, wid));
    public List<ResourceRecord> GetWorkloadMembers(string wid) => WithConn(c => SqlLedgerOps.ReadWorkloadMembers(c, null, wid));
    public List<(WorkloadRow Workload, List<ResourceRecord> Members)> GetAllWorkloadsWithMembers() =>
        WithConn(c => SqlLedgerOps.ReadAllWorkloadsWithMembers(c, null));
    public PlanRow? GetPlan(string pid) => WithConn(c => SqlLedgerOps.ReadPlan(c, null, pid));

    public string? GetCacheStamp()
    {
        var dataVer = WithConn(c => SqlLedgerOps.Scalar<long>(c, null, "PRAGMA data_version"));
        return $"{Volatile.Read(ref _workloadWriteGen)}:{dataVer}";
    }

    public string? GetDeliveryCacheStamp()
    {
        var dataVer = WithConn(c => SqlLedgerOps.Scalar<long>(c, null, "PRAGMA data_version"));
        return $"{Volatile.Read(ref _writeGen)}:{dataVer}";
    }

    public Task RunInTransactionAsync(Func<ILedgerTransaction, Task> action, CancellationToken ct = default) =>
        RunInTransactionAsync<int>(async tx => { await action(tx); return 0; }, ct);

    public async Task<T> RunInTransactionAsync<T>(Func<ILedgerTransaction, Task<T>> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct);
        try
        {
            var conn = EnsureConn();
            var tx = new SqlLedgerTransaction(conn, null, Dialect);
            var result = await _database.RunInTransactionAsync(conn, () => action(tx));
            if (tx.MutatedWorkloads) Interlocked.Increment(ref _workloadWriteGen);
            Interlocked.Increment(ref _writeGen);
            return result;
        }
        finally { _gate.Release(); }
    }

    public T RunInTransaction<T>(Func<ILedgerTransaction, T> action)
    {
        _gate.Wait();
        var prev = _database.AmbientConnection;
        try
        {
            var conn = EnsureConn();
            _database.SetAmbientConnection(conn);
            var tx = new SqlLedgerTransaction(conn, null, Dialect);
            var result = LedgerDatabase.WithImmediateTransaction(conn, () => action(tx));
            if (tx.MutatedWorkloads) Interlocked.Increment(ref _workloadWriteGen);
            Interlocked.Increment(ref _writeGen);
            return result;
        }
        finally { _database.SetAmbientConnection(prev); _gate.Release(); }
    }

    public void RunInTransaction(Action<ILedgerTransaction> action) => RunInTransaction(tx => { action(tx); return 0; });

    public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson) =>
        WithConn(c => SqlLedgerOps.Exec(c, null, Dialect.UpsertDemoTagsIfMissing, ("@id", resourceId), ("@tags", tagsJson)));
    public string? GetDemoTags(string resourceId) =>
        WithConn(c => SqlLedgerOps.Scalar<string>(c, null, SqlLedgerOps.SelectDemoTags, ("@id", resourceId)));
    public void UpdateDemoTags(string resourceId, string tagsJson) =>
        WithConn(c => SqlLedgerOps.Exec(c, null, SqlLedgerOps.UpdateDemoTags, ("@tags", tagsJson), ("@id", resourceId)));

    public void Dispose()
    {
        _gate.Wait();
        try { _conn?.Dispose(); _conn = null; }
        finally { _gate.Release(); }
    }
}
