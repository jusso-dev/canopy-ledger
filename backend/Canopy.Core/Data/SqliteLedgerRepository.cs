using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;
using Microsoft.Data.Sqlite;

namespace Canopy.Core.Data;

public sealed class SqliteLedgerRepository : ILedgerRepository
{
    private readonly LedgerDatabase _database;

    public SqliteLedgerRepository(string dbPath)
        : this(new LedgerDatabase(dbPath))
    {
    }

    public SqliteLedgerRepository(LedgerDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public string ProviderName => "sqlite";

    public LedgerDatabase Database => _database;

    public void Initialise(CanopyConfig cfg) => _database.Initialise(cfg);

    public Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var conn = _database.Connect();
            var val = LedgerDatabase.ExecuteScalar<long>(conn, "SELECT 1");
            return Task.FromResult(val == 1);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Task.FromResult(false);
        }
    }

    public string GetOrCreateSessionKey() => _database.GetOrCreateSessionKey();

    public long GetWorkloadCount()
    {
        using var conn = _database.Connect();
        return LedgerDatabase.ExecuteScalar<long>(conn, "SELECT count(*) FROM workloads");
    }

    public string? GetMeta(string key)
    {
        using var conn = _database.Connect();
        return ReadMeta(conn, key);
    }

    public async Task RunInTransactionAsync(Func<ILedgerTransaction, Task> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await RunInTransactionAsync<int>(async tx =>
        {
            await action(tx);
            return 0;
        }, ct);
    }

    public async Task<T> RunInTransactionAsync<T>(Func<ILedgerTransaction, Task<T>> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var conn = _database.Connect();
        var tx = new SqliteLedgerTransaction(conn);
        return await _database.RunInTransactionAsync(conn, () => action(tx));
    }

    public T RunInTransaction<T>(Func<ILedgerTransaction, T> action)
    {
        using var conn = _database.Connect();
        var previous = _database.AmbientConnection;
        _database.SetAmbientConnection(conn);
        try
        {
            var tx = new SqliteLedgerTransaction(conn);
            return LedgerDatabase.WithImmediateTransaction(conn, () => action(tx));
        }
        finally
        {
            _database.SetAmbientConnection(previous);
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
        using var conn = _database.Connect();
        return ReadMaxAuditSeq(conn);
    }

    public List<AuditEntry> GetAuditRows(long before, int limit = 100)
    {
        using var conn = _database.Connect();
        return ReadAuditRows(conn, before, limit);
    }

    public List<string> GetAllWorkloadIdsOrderedByName()
    {
        using var conn = _database.Connect();
        return ReadAllWorkloadIdsOrderedByName(conn);
    }

    public WorkloadRow? GetWorkloadRow(string wid)
    {
        using var conn = _database.Connect();
        return ReadWorkloadRow(conn, wid);
    }

    public List<ResourceRecord> GetWorkloadMembers(string wid)
    {
        using var conn = _database.Connect();
        return ReadWorkloadMembers(conn, wid);
    }

    public PlanRow? GetPlan(string pid)
    {
        using var conn = _database.Connect();
        return ReadPlan(conn, pid);
    }

    public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson)
    {
        var ambient = _database.AmbientConnection;
        if (ambient is not null)
        {
            ExecUpsertDemoTagsIfMissing(ambient, resourceId, tagsJson);
            return;
        }

        using var conn = _database.Connect();
        ExecUpsertDemoTagsIfMissing(conn, resourceId, tagsJson);
    }

    public string? GetDemoTags(string resourceId)
    {
        var ambient = _database.AmbientConnection;
        if (ambient is not null)
        {
            return ReadDemoTags(ambient, resourceId);
        }

        using var conn = _database.Connect();
        return ReadDemoTags(conn, resourceId);
    }

    public void UpdateDemoTags(string resourceId, string tagsJson)
    {
        var ambient = _database.AmbientConnection;
        if (ambient is not null)
        {
            ExecUpdateDemoTags(ambient, resourceId, tagsJson);
            return;
        }

        using var conn = _database.Connect();
        ExecUpdateDemoTags(conn, resourceId, tagsJson);
    }

    public void Dispose()
    {
        // Connections are created with Pooling=false and disposed per operation.
    }

    internal static long ReadMaxAuditSeq(SqliteConnection conn) =>
        LedgerDatabase.ExecuteScalar<long>(conn, "SELECT coalesce(max(seq), 0) FROM audit");

    internal static string? ReadMeta(SqliteConnection conn, string key) =>
        LedgerDatabase.ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key=$key", ("$key", key));

    internal static List<AuditEntry> ReadAuditRows(SqliteConnection conn, long before, int limit)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seq, at, actor, event, workload, detail FROM audit WHERE seq < $before ORDER BY seq DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$before", before);
        cmd.Parameters.AddWithValue("$limit", limit);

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

    internal static List<string> ReadAllWorkloadIdsOrderedByName(SqliteConnection conn)
    {
        var ids = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM workloads ORDER BY name";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }
        return ids;
    }

    internal static WorkloadRow? ReadWorkloadRow(SqliteConnection conn, string wid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, sub, revision, signature, team, classification, criticality,
                   confirmed, reviewer, exclusions
            FROM workloads
            WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id", wid);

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

    internal static List<ResourceRecord> ReadWorkloadMembers(SqliteConnection conn, string wid)
    {
        var list = new List<ResourceRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, workload, name, kind, tags, posture, compute FROM resources WHERE workload=$wid ORDER BY id";
        cmd.Parameters.AddWithValue("$wid", wid);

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

    internal static PlanRow? ReadPlan(SqliteConnection conn, string pid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, workload, revision, created, entries FROM plans WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", pid);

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

    internal static void ExecUpsertDemoTagsIfMissing(SqliteConnection conn, string resourceId, string tagsJson)
    {
        LedgerDatabase.ExecuteNonQuery(
            conn,
            "INSERT OR IGNORE INTO demo_tags(id, tags) VALUES($id, $tags)",
            ("$id", resourceId),
            ("$tags", tagsJson));
    }

    internal static string? ReadDemoTags(SqliteConnection conn, string resourceId) =>
        LedgerDatabase.ExecuteScalar<string>(
            conn,
            "SELECT tags FROM demo_tags WHERE id=$id",
            ("$id", resourceId));

    internal static void ExecUpdateDemoTags(SqliteConnection conn, string resourceId, string tagsJson)
    {
        LedgerDatabase.ExecuteNonQuery(
            conn,
            "UPDATE demo_tags SET tags=$tags WHERE id=$id",
            ("$tags", tagsJson),
            ("$id", resourceId));
    }

    private sealed class SqliteLedgerTransaction(SqliteConnection conn) : ILedgerTransaction
    {
        public long GetMaxAuditSeq() => ReadMaxAuditSeq(conn);

        public void WriteAudit(string actor, string evt, string? workload, object detail) =>
            LedgerDatabase.WriteAudit(conn, actor, evt, workload, detail);

        public List<AuditEntry> GetAuditRows(long before, int limit = 100) =>
            ReadAuditRows(conn, before, limit);

        public List<string> GetAllWorkloadIdsOrderedByName() =>
            ReadAllWorkloadIdsOrderedByName(conn);

        public WorkloadRow? GetWorkloadRow(string wid) =>
            ReadWorkloadRow(conn, wid);

        public List<ResourceRecord> GetWorkloadMembers(string wid) =>
            ReadWorkloadMembers(conn, wid);

        public string? GetMeta(string key) =>
            ReadMeta(conn, key);

        public void SetMeta(string key, string value)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT OR REPLACE INTO meta(key, value) VALUES($key, $value)",
                ("$key", key),
                ("$value", value));
        }

        public void DeleteAllResources()
        {
            LedgerDatabase.ExecuteNonQuery(conn, "DELETE FROM resources");
        }

        public string? GetWorkloadSignature(string wid) =>
            LedgerDatabase.ExecuteScalar<string>(
                conn,
                "SELECT signature FROM workloads WHERE id=$id",
                ("$id", wid));

        public void InsertWorkload(string id, string name, string sub, long revision, string signature)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT INTO workloads(id, name, sub, revision, signature) VALUES($id, $name, $sub, $rev, $sig)",
                ("$id", id),
                ("$name", name),
                ("$sub", sub),
                ("$rev", revision),
                ("$sig", signature));
        }

        public void UpdateWorkloadSignatureAndInvalidate(string id, long revision, string signature)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE workloads SET revision=$rev, signature=$sig, confirmed=NULL, reviewer=NULL WHERE id=$id",
                ("$rev", revision),
                ("$sig", signature),
                ("$id", id));
        }

        public void InsertResource(string id, string workload, string name, string kind, string tagsJson, string posture, string? computeJson = null)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT INTO resources(id, workload, name, kind, tags, posture, compute) VALUES($id, $wid, $name, $kind, $tags, $posture, $compute)",
                ("$id", id),
                ("$wid", workload),
                ("$name", name),
                ("$kind", kind),
                ("$tags", tagsJson),
                ("$posture", posture),
                ("$compute", computeJson));
        }

        public void DeleteOrphanWorkloads()
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "DELETE FROM workloads WHERE id NOT IN (SELECT workload FROM resources)");
        }

        public void UpdateWorkloadRedirect(string id, string team, long revision)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE workloads SET team=$team, revision=$rev, confirmed=NULL, reviewer=NULL WHERE id=$id",
                ("$team", team),
                ("$rev", revision),
                ("$id", id));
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
            LedgerDatabase.ExecuteNonQuery(
                conn,
                """
                UPDATE workloads
                SET team=$team, classification=$cls, criticality=$crit, exclusions=$excl,
                    confirmed=$now, reviewer=$actor, revision=$rev
                WHERE id=$id
                """,
                ("$team", team),
                ("$cls", classification),
                ("$crit", criticality),
                ("$excl", exclusionsJson),
                ("$now", confirmedAt),
                ("$actor", reviewer),
                ("$rev", revision),
                ("$id", id));
        }

        public void InsertPlan(string id, string workload, long revision, string created, string entriesJson)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT INTO plans(id, workload, revision, created, entries) VALUES($id, $wid, $rev, $created, $entries)",
                ("$id", id),
                ("$wid", workload),
                ("$rev", revision),
                ("$created", created),
                ("$entries", entriesJson));
        }

        public PlanRow? GetPlan(string pid) => ReadPlan(conn, pid);

        public void UpdateResourceTagsAndWorkloadSignature(
            string resourceId,
            string tagsJson,
            string workloadId,
            string signature)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE resources SET tags=$tags WHERE id=$id",
                ("$tags", tagsJson),
                ("$id", resourceId));

            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE workloads SET signature=$sig WHERE id=$id",
                ("$sig", signature),
                ("$id", workloadId));
        }

        public bool HasDelivery(string workloadId, string cycle)
        {
            var count = LedgerDatabase.ExecuteScalar<long>(
                conn,
                "SELECT count(*) FROM deliveries WHERE workload=$wid AND cycle=$cycle",
                ("$wid", workloadId),
                ("$cycle", cycle));
            return count > 0;
        }

        public void InsertDelivery(string workloadId, string cycle, string at)
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "INSERT INTO deliveries(workload, cycle, at) VALUES($wid, $cycle, $at)",
                ("$wid", workloadId),
                ("$cycle", cycle),
                ("$at", at));
        }

        public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson) =>
            ExecUpsertDemoTagsIfMissing(conn, resourceId, tagsJson);

        public string? GetDemoTags(string resourceId) =>
            ReadDemoTags(conn, resourceId);

        public void UpdateDemoTags(string resourceId, string tagsJson) =>
            ExecUpdateDemoTags(conn, resourceId, tagsJson);
    }
}
