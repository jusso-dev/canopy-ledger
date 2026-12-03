using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;
using Npgsql;

namespace Canopy.Core.Data;

public sealed class PostgresLedgerRepository : ILedgerRepository
{
    public const string OssRdbmsEntraScope = "https://ossrdbms-aad.database.windows.net/.default";

    /// <summary>
    /// Fixed 64-bit advisory lock key ("CANOPYLD" in ASCII) used inside SERIALIZABLE transactions
    /// to serialize writers like SQLite's BEGIN IMMEDIATE and prevent spurious 40001 conflicts.
    /// </summary>
    public const long AdvisoryLockKey = 0x43414E4F50594C44L;

    public const string SchemaDdl = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS workloads (
            id TEXT PRIMARY KEY,
            name TEXT,
            sub TEXT,
            revision BIGINT,
            signature TEXT,
            team TEXT,
            classification TEXT,
            criticality TEXT,
            confirmed TEXT,
            reviewer TEXT,
            exclusions TEXT NOT NULL DEFAULT '[]'
        );
        CREATE TABLE IF NOT EXISTS resources (
            id TEXT PRIMARY KEY,
            workload TEXT REFERENCES workloads(id),
            name TEXT,
            kind TEXT,
            tags TEXT,
            posture TEXT
        );
        ALTER TABLE resources ADD COLUMN IF NOT EXISTS compute TEXT;
        CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload);
        CREATE TABLE IF NOT EXISTS audit (
            seq BIGSERIAL PRIMARY KEY,
            at TEXT,
            actor TEXT,
            event TEXT,
            workload TEXT,
            detail TEXT
        );
        CREATE TABLE IF NOT EXISTS deliveries (
            workload TEXT,
            cycle TEXT,
            at TEXT,
            PRIMARY KEY (workload, cycle)
        );
        CREATE TABLE IF NOT EXISTS plans (
            id TEXT PRIMARY KEY,
            workload TEXT,
            revision BIGINT,
            created TEXT,
            entries TEXT
        );
        CREATE TABLE IF NOT EXISTS demo_tags (
            id TEXT PRIMARY KEY,
            tags TEXT
        );
        """;

    public static class Sql
    {
        public const string HealthCheck = "SELECT 1";
        public const string AcquireAdvisoryLock = "SELECT pg_advisory_xact_lock(@lockKey)";
        public const string InsertMetaIfMissing = "INSERT INTO meta (key, value) VALUES (@key, @value) ON CONFLICT (key) DO NOTHING";
        public const string UpsertMeta = "INSERT INTO meta (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value";
        public const string SelectMeta = "SELECT value FROM meta WHERE key = @key";
        public const string CountWorkloads = "SELECT COUNT(*) FROM workloads";
        public const string MaxAuditSeq = "SELECT COALESCE(MAX(seq), 0) FROM audit";
        public const string InsertAudit = "INSERT INTO audit (at, actor, event, workload, detail) VALUES (@at, @actor, @event, @workload, @detail)";
        public const string SelectAuditRows = "SELECT seq, at, actor, event, workload, detail FROM audit WHERE seq < @before ORDER BY seq DESC LIMIT @limit";
        public const string SelectAllWorkloadIds = "SELECT id FROM workloads ORDER BY name";
        public const string SelectWorkloadRow = """
            SELECT id, name, sub, revision, signature, team, classification, criticality,
                   confirmed, reviewer, exclusions
            FROM workloads
            WHERE id = @id
            """;
        public const string SelectWorkloadMembers = "SELECT id, workload, name, kind, tags, posture, compute FROM resources WHERE workload = @wid ORDER BY id";
        public const string SelectWorkloadSignature = "SELECT signature FROM workloads WHERE id = @id";
        public const string DeleteAllResources = "DELETE FROM resources";
        public const string InsertWorkload = "INSERT INTO workloads (id, name, sub, revision, signature) VALUES (@id, @name, @sub, @rev, @sig)";
        public const string UpdateWorkloadSignatureAndInvalidate = "UPDATE workloads SET revision = @rev, signature = @sig, confirmed = NULL, reviewer = NULL WHERE id = @id";
        public const string InsertResource = "INSERT INTO resources (id, workload, name, kind, tags, posture, compute) VALUES (@id, @wid, @name, @kind, @tags, @posture, @compute)";
        public const string DeleteOrphanWorkloads = "DELETE FROM workloads WHERE id NOT IN (SELECT workload FROM resources WHERE workload IS NOT NULL)";
        public const string UpdateWorkloadRedirect = "UPDATE workloads SET team = @team, revision = @rev, confirmed = NULL, reviewer = NULL WHERE id = @id";
        public const string UpdateWorkloadConfirm = """
            UPDATE workloads
            SET team = @team, classification = @cls, criticality = @crit, exclusions = @excl,
                confirmed = @now, reviewer = @actor, revision = @rev
            WHERE id = @id
            """;
        public const string InsertPlan = "INSERT INTO plans (id, workload, revision, created, entries) VALUES (@id, @wid, @rev, @created, @entries)";
        public const string SelectPlan = "SELECT id, workload, revision, created, entries FROM plans WHERE id = @id";
        public const string UpdateResourceTags = "UPDATE resources SET tags = @tags WHERE id = @id";
        public const string UpdateWorkloadSignature = "UPDATE workloads SET signature = @sig WHERE id = @id";
        public const string CountDelivery = "SELECT COUNT(*) FROM deliveries WHERE workload = @wid AND cycle = @cycle";
        public const string InsertDelivery = "INSERT INTO deliveries (workload, cycle, at) VALUES (@wid, @cycle, @at)";
        public const string UpsertDemoTagsIfMissing = "INSERT INTO demo_tags (id, tags) VALUES (@id, @tags) ON CONFLICT (id) DO NOTHING";
        public const string SelectDemoTags = "SELECT tags FROM demo_tags WHERE id = @id";
        public const string UpdateDemoTags = "UPDATE demo_tags SET tags = @tags WHERE id = @id";
    }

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
        {
            throw new ArgumentException("PostgreSQL connection string is required", nameof(connectionString));
        }

        // Validate connection string syntax up front.
        var csb = new NpgsqlConnectionStringBuilder(connectionString);

        UseManagedIdentity = useManagedIdentity;
        ManagedIdentityClientId = managedIdentityClientId;

        if (useManagedIdentity)
        {
            // Npgsql rejects Password/Passfile when a periodic password provider is registered.
            csb.Password = null;
            csb.Passfile = null;
        }

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(csb.ConnectionString);
        if (useManagedIdentity)
        {
            Func<CancellationToken, ValueTask<string>> provider = tokenProvider
                ?? CreateEntraTokenProvider(managedIdentityClientId);

            dataSourceBuilder.UsePeriodicPasswordProvider(
                async (_, ct) => await provider(ct).ConfigureAwait(false),
                TimeSpan.FromMinutes(55),
                TimeSpan.FromSeconds(10));
        }

        _dataSource = dataSourceBuilder.Build();
    }

    public string ProviderName => "postgres";

    public bool UseManagedIdentity { get; }

    public string? ManagedIdentityClientId { get; }

    public void Initialise(CanopyConfig cfg)
    {
        using (var conn = _dataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = SchemaDdl;
            cmd.ExecuteNonQuery();
        }

        // Prevent a live process from opening a fixture database, or crossing tenants.
        var realm = $"{cfg.Mode}:{cfg.TenantId ?? "local"}";
        RunInTransaction(tx =>
        {
            var pgTx = (PostgresLedgerTransaction)tx;
            pgTx.InsertMetaIfMissing("realm", realm);
            var stored = tx.GetMeta("realm");
            if (!string.Equals(stored, realm, StringComparison.Ordinal))
            {
                throw new ArgumentException("Database belongs to another tenant or mode");
            }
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
            var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result is not null && Convert.ToInt64(result) == 1L;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public string GetOrCreateSessionKey()
    {
        return RunInTransaction(tx =>
        {
            var generated = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var pgTx = (PostgresLedgerTransaction)tx;
            pgTx.InsertMetaIfMissing("session_key", generated);
            return tx.GetMeta("session_key")
                ?? throw new InvalidOperationException("Session key missing");
        });
    }

    public long GetWorkloadCount()
    {
        using var conn = _dataSource.OpenConnection();
        return ExecuteScalar<long>(conn, null, Sql.CountWorkloads);
    }

    public string? GetMeta(string key)
    {
        using var conn = _dataSource.OpenConnection();
        return ReadMeta(conn, null, key);
    }

    public async Task RunInTransactionAsync(Func<ILedgerTransaction, Task> action, CancellationToken ct = default)
    {
        await RunInTransactionAsync<int>(async tx =>
        {
            await action(tx).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    public async Task<T> RunInTransactionAsync<T>(Func<ILedgerTransaction, Task<T>> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var npgTx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);

        var previous = _ambient.Value;
        _ambient.Value = new AmbientContext(conn, npgTx);
        try
        {
            await AcquireAdvisoryLockAsync(conn, npgTx, ct).ConfigureAwait(false);
            var tx = new PostgresLedgerTransaction(conn, npgTx);
            var result = await action(tx).ConfigureAwait(false);
            await npgTx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch
        {
            try
            {
                await npgTx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore rollback errors if connection already reset
            }
            throw;
        }
        finally
        {
            _ambient.Value = previous;
        }
    }

    public T RunInTransaction<T>(Func<ILedgerTransaction, T> action)
    {
        using var conn = _dataSource.OpenConnection();
        using var npgTx = conn.BeginTransaction(IsolationLevel.Serializable);

        var previous = _ambient.Value;
        _ambient.Value = new AmbientContext(conn, npgTx);
        try
        {
            AcquireAdvisoryLock(conn, npgTx);
            var tx = new PostgresLedgerTransaction(conn, npgTx);
            var result = action(tx);
            npgTx.Commit();
            return result;
        }
        catch
        {
            try
            {
                npgTx.Rollback();
            }
            catch
            {
                // Ignore rollback errors if connection already reset
            }
            throw;
        }
        finally
        {
            _ambient.Value = previous;
        }
    }

    public void RunInTransaction(Action<ILedgerTransaction> action)
    {
        RunInTransaction<int>(tx =>
        {
            action(tx);
            return 0;
        });
    }

    public long GetMaxAuditSeq()
    {
        using var conn = _dataSource.OpenConnection();
        return ReadMaxAuditSeq(conn, null);
    }

    public List<AuditEntry> GetAuditRows(long before, int limit = 100)
    {
        using var conn = _dataSource.OpenConnection();
        return ReadAuditRows(conn, null, before, limit);
    }

    public List<string> GetAllWorkloadIdsOrderedByName()
    {
        using var conn = _dataSource.OpenConnection();
        return ReadAllWorkloadIdsOrderedByName(conn, null);
    }

    public WorkloadRow? GetWorkloadRow(string wid)
    {
        using var conn = _dataSource.OpenConnection();
        return ReadWorkloadRow(conn, null, wid);
    }

    public List<ResourceRecord> GetWorkloadMembers(string wid)
    {
        using var conn = _dataSource.OpenConnection();
        return ReadWorkloadMembers(conn, null, wid);
    }

    public PlanRow? GetPlan(string pid)
    {
        using var conn = _dataSource.OpenConnection();
        return ReadPlan(conn, null, pid);
    }

    public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson)
    {
        var ambient = _ambient.Value;
        if (ambient is not null)
        {
            ExecUpsertDemoTagsIfMissing(ambient.Connection, ambient.Transaction, resourceId, tagsJson);
            return;
        }

        using var conn = _dataSource.OpenConnection();
        ExecUpsertDemoTagsIfMissing(conn, null, resourceId, tagsJson);
    }

    public string? GetDemoTags(string resourceId)
    {
        var ambient = _ambient.Value;
        if (ambient is not null)
        {
            return ReadDemoTags(ambient.Connection, ambient.Transaction, resourceId);
        }

        using var conn = _dataSource.OpenConnection();
        return ReadDemoTags(conn, null, resourceId);
    }

    public void UpdateDemoTags(string resourceId, string tagsJson)
    {
        var ambient = _ambient.Value;
        if (ambient is not null)
        {
            ExecUpdateDemoTags(ambient.Connection, ambient.Transaction, resourceId, tagsJson);
            return;
        }

        using var conn = _dataSource.OpenConnection();
        ExecUpdateDemoTags(conn, null, resourceId, tagsJson);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _dataSource.Dispose();
        }
    }

    private static Func<CancellationToken, ValueTask<string>> CreateEntraTokenProvider(string? managedIdentityClientId)
    {
        TokenCredential credential = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new DefaultAzureCredential()
            : new ManagedIdentityCredential(managedIdentityClientId);

        return async ct =>
        {
            var token = await credential.GetTokenAsync(
                new TokenRequestContext([OssRdbmsEntraScope]),
                ct).ConfigureAwait(false);
            return token.Token;
        };
    }

    private static void AcquireAdvisoryLock(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        using var cmd = CreateCommand(conn, tx, Sql.AcquireAdvisoryLock, ("@lockKey", AdvisoryLockKey));
        cmd.ExecuteNonQuery();
    }

    private static async Task AcquireAdvisoryLockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = CreateCommand(conn, tx, Sql.AcquireAdvisoryLock, ("@lockKey", AdvisoryLockKey));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlCommand CreateCommand(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return cmd;
    }

    private static int ExecuteNonQuery(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = CreateCommand(conn, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static T? ExecuteScalar<T>(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = CreateCommand(conn, tx, sql, parameters);
        var result = cmd.ExecuteScalar();
        if (result is null || result is DBNull)
        {
            return default;
        }
        return (T)Convert.ChangeType(result, typeof(T));
    }

    private static long ReadMaxAuditSeq(NpgsqlConnection conn, NpgsqlTransaction? tx) =>
        ExecuteScalar<long>(conn, tx, Sql.MaxAuditSeq);

    private static string? ReadMeta(NpgsqlConnection conn, NpgsqlTransaction? tx, string key) =>
        ExecuteScalar<string>(conn, tx, Sql.SelectMeta, ("@key", key));

    private static List<AuditEntry> ReadAuditRows(NpgsqlConnection conn, NpgsqlTransaction? tx, long before, int limit)
    {
        using var cmd = CreateCommand(conn, tx, Sql.SelectAuditRows, ("@before", before), ("@limit", limit));
        var rows = new List<AuditEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new AuditEntry
            {
                Seq = reader.GetInt64(0),
                At = reader.GetString(1),
                Actor = reader.GetString(2),
                Event = reader.GetString(3),
                Workload = reader.IsDBNull(4) ? null : reader.GetString(4),
                Detail = reader.GetString(5)
            });
        }
        return rows;
    }

    private static List<string> ReadAllWorkloadIdsOrderedByName(NpgsqlConnection conn, NpgsqlTransaction? tx)
    {
        var ids = new List<string>();
        using var cmd = CreateCommand(conn, tx, Sql.SelectAllWorkloadIds);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    private static WorkloadRow? ReadWorkloadRow(NpgsqlConnection conn, NpgsqlTransaction? tx, string wid)
    {
        using var cmd = CreateCommand(conn, tx, Sql.SelectWorkloadRow, ("@id", wid));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new WorkloadRow
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Sub = reader.GetString(2),
            Revision = reader.GetInt64(3),
            Signature = reader.GetString(4),
            Team = reader.IsDBNull(5) ? null : reader.GetString(5),
            Classification = reader.IsDBNull(6) ? null : reader.GetString(6),
            Criticality = reader.IsDBNull(7) ? null : reader.GetString(7),
            Confirmed = reader.IsDBNull(8) ? null : reader.GetString(8),
            Reviewer = reader.IsDBNull(9) ? null : reader.GetString(9),
            ExclusionsJson = reader.GetString(10)
        };
    }

    private static List<ResourceRecord> ReadWorkloadMembers(NpgsqlConnection conn, NpgsqlTransaction? tx, string wid)
    {
        var list = new List<ResourceRecord>();
        using var cmd = CreateCommand(conn, tx, Sql.SelectWorkloadMembers, ("@wid", wid));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ResourceRecord
            {
                Id = reader.GetString(0),
                Workload = reader.GetString(1),
                Name = reader.GetString(2),
                Kind = reader.GetString(3),
                Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4)) ?? new Dictionary<string, string>(),
                Posture = reader.GetString(5),
                Compute = ComputeProfile.Parse(reader.IsDBNull(6) ? null : reader.GetString(6))
            });
        }
        return list;
    }

    private static PlanRow? ReadPlan(NpgsqlConnection conn, NpgsqlTransaction? tx, string pid)
    {
        using var cmd = CreateCommand(conn, tx, Sql.SelectPlan, ("@id", pid));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new PlanRow
        {
            Id = reader.GetString(0),
            Workload = reader.GetString(1),
            Revision = reader.GetInt64(2),
            Created = reader.GetString(3),
            EntriesJson = reader.GetString(4)
        };
    }

    private static void ExecUpsertDemoTagsIfMissing(NpgsqlConnection conn, NpgsqlTransaction? tx, string resourceId, string tagsJson)
    {
        ExecuteNonQuery(
            conn,
            tx,
            Sql.UpsertDemoTagsIfMissing,
            ("@id", resourceId),
            ("@tags", tagsJson));
    }

    private static string? ReadDemoTags(NpgsqlConnection conn, NpgsqlTransaction? tx, string resourceId) =>
        ExecuteScalar<string>(conn, tx, Sql.SelectDemoTags, ("@id", resourceId));

    private static void ExecUpdateDemoTags(NpgsqlConnection conn, NpgsqlTransaction? tx, string resourceId, string tagsJson)
    {
        ExecuteNonQuery(
            conn,
            tx,
            Sql.UpdateDemoTags,
            ("@tags", tagsJson),
            ("@id", resourceId));
    }

    private sealed record AmbientContext(NpgsqlConnection Connection, NpgsqlTransaction Transaction);

    private sealed class PostgresLedgerTransaction(NpgsqlConnection conn, NpgsqlTransaction tx) : ILedgerTransaction
    {
        internal void InsertMetaIfMissing(string key, string value)
        {
            ExecuteNonQuery(conn, tx, Sql.InsertMetaIfMissing, ("@key", key), ("@value", value));
        }

        public long GetMaxAuditSeq() => ReadMaxAuditSeq(conn, tx);

        public void WriteAudit(string actor, string evt, string? workload, object detail)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.InsertAudit,
                ("@at", LedgerDatabase.NowIso()),
                ("@actor", actor),
                ("@event", evt),
                ("@workload", workload),
                ("@detail", CanonicalJson.Dump(detail)));
        }

        public List<AuditEntry> GetAuditRows(long before, int limit = 100) =>
            ReadAuditRows(conn, tx, before, limit);

        public List<string> GetAllWorkloadIdsOrderedByName() =>
            ReadAllWorkloadIdsOrderedByName(conn, tx);

        public WorkloadRow? GetWorkloadRow(string wid) =>
            ReadWorkloadRow(conn, tx, wid);

        public List<ResourceRecord> GetWorkloadMembers(string wid) =>
            ReadWorkloadMembers(conn, tx, wid);

        public string? GetMeta(string key) => ReadMeta(conn, tx, key);

        public void SetMeta(string key, string value)
        {
            ExecuteNonQuery(conn, tx, Sql.UpsertMeta, ("@key", key), ("@value", value));
        }

        public void DeleteAllResources()
        {
            ExecuteNonQuery(conn, tx, Sql.DeleteAllResources);
        }

        public string? GetWorkloadSignature(string wid) =>
            ExecuteScalar<string>(conn, tx, Sql.SelectWorkloadSignature, ("@id", wid));

        public void InsertWorkload(string id, string name, string sub, long revision, string signature)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.InsertWorkload,
                ("@id", id),
                ("@name", name),
                ("@sub", sub),
                ("@rev", revision),
                ("@sig", signature));
        }

        public void UpdateWorkloadSignatureAndInvalidate(string id, long revision, string signature)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.UpdateWorkloadSignatureAndInvalidate,
                ("@rev", revision),
                ("@sig", signature),
                ("@id", id));
        }

        public void InsertResource(string id, string workload, string name, string kind, string tagsJson, string posture, string? computeJson = null)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.InsertResource,
                ("@id", id),
                ("@wid", workload),
                ("@name", name),
                ("@kind", kind),
                ("@tags", tagsJson),
                ("@posture", posture),
                ("@compute", computeJson));
        }

        public void DeleteOrphanWorkloads()
        {
            ExecuteNonQuery(conn, tx, Sql.DeleteOrphanWorkloads);
        }

        public void UpdateWorkloadRedirect(string id, string team, long revision)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.UpdateWorkloadRedirect,
                ("@team", team),
                ("@rev", revision),
                ("@id", id));
        }

        public void UpdateWorkloadConfirm(
            string id,
            string team,
            string classification,
            string criticality,
            string exclusionsJson,
            string confirmedAt,
            string reviewer,
            long revision)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.UpdateWorkloadConfirm,
                ("@team", team),
                ("@cls", classification),
                ("@crit", criticality),
                ("@excl", exclusionsJson),
                ("@now", confirmedAt),
                ("@actor", reviewer),
                ("@rev", revision),
                ("@id", id));
        }

        public void InsertPlan(string id, string workload, long revision, string created, string entriesJson)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.InsertPlan,
                ("@id", id),
                ("@wid", workload),
                ("@rev", revision),
                ("@created", created),
                ("@entries", entriesJson));
        }

        public PlanRow? GetPlan(string pid) => ReadPlan(conn, tx, pid);

        public void UpdateResourceTagsAndWorkloadSignature(
            string resourceId,
            string tagsJson,
            string workloadId,
            string signature)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.UpdateResourceTags,
                ("@tags", tagsJson),
                ("@id", resourceId));

            ExecuteNonQuery(
                conn,
                tx,
                Sql.UpdateWorkloadSignature,
                ("@sig", signature),
                ("@id", workloadId));
        }

        public bool HasDelivery(string workloadId, string cycle)
        {
            var count = ExecuteScalar<long>(
                conn,
                tx,
                Sql.CountDelivery,
                ("@wid", workloadId),
                ("@cycle", cycle));
            return count > 0;
        }

        public void InsertDelivery(string workloadId, string cycle, string at)
        {
            ExecuteNonQuery(
                conn,
                tx,
                Sql.InsertDelivery,
                ("@wid", workloadId),
                ("@cycle", cycle),
                ("@at", at));
        }

        public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson) =>
            ExecUpsertDemoTagsIfMissing(conn, tx, resourceId, tagsJson);

        public string? GetDemoTags(string resourceId) =>
            ReadDemoTags(conn, tx, resourceId);

        public void UpdateDemoTags(string resourceId, string tagsJson) =>
            ExecUpdateDemoTags(conn, tx, resourceId, tagsJson);
    }
}
