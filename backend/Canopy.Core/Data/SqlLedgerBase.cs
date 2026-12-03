using System.Data.Common;
using System.Text.Json;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;

namespace Canopy.Core.Data;

internal readonly record struct SqlDialect(string InsertMetaIfMissing, string UpsertMeta, string UpsertDemoTagsIfMissing);

internal static class SqlLedgerOps
{
    public const string SelectAllWorkloads = "SELECT id, name, sub, revision, signature, team, classification, criticality, confirmed, reviewer, exclusions FROM workloads ORDER BY name";
    public const string SelectWorkloadRow = "SELECT id, name, sub, revision, signature, team, classification, criticality, confirmed, reviewer, exclusions FROM workloads WHERE id = @id";
    public const string SelectWorkloadMembers = "SELECT id, workload, name, kind, tags, posture, compute FROM resources WHERE workload = @wid ORDER BY id";
    public const string SelectAllResources = "SELECT id, workload, name, kind, tags, posture, compute FROM resources ORDER BY workload, id";
    public const string SelectAllWorkloadIds = "SELECT id FROM workloads ORDER BY name";
    public const string SelectAllSignatures = "SELECT id, signature FROM workloads";
    public const string SelectWorkloadSignature = "SELECT signature FROM workloads WHERE id = @id";
    public const string InsertWorkload = "INSERT INTO workloads (id, name, sub, revision, signature) VALUES (@id, @name, @sub, @rev, @sig)";
    public const string UpdateWorkloadSignatureAndInvalidate = "UPDATE workloads SET revision = @rev, signature = @sig, confirmed = NULL, reviewer = NULL, exclusions = '[]' WHERE id = @id";
    public const string InsertResource = "INSERT INTO resources (id, workload, name, kind, tags, posture, compute) VALUES (@id, @wid, @name, @kind, @tags, @posture, @compute)";
    public const string DeleteAllResources = "DELETE FROM resources";
    public const string DeleteOrphanWorkloads = "DELETE FROM workloads WHERE id NOT IN (SELECT workload FROM resources WHERE workload IS NOT NULL)";
    public const string UpdateWorkloadRedirect = "UPDATE workloads SET team = @team, revision = @rev, confirmed = NULL, reviewer = NULL WHERE id = @id";
    public const string UpdateWorkloadConfirm = "UPDATE workloads SET team = @team, classification = @cls, criticality = @crit, exclusions = @excl, confirmed = @now, reviewer = @actor, revision = @rev WHERE id = @id";
    public const string InsertPlan = "INSERT INTO plans (id, workload, revision, created, entries) VALUES (@id, @wid, @rev, @created, @entries)";
    public const string SelectPlan = "SELECT id, workload, revision, created, entries FROM plans WHERE id = @id";
    public const string UpdateResourceTags = "UPDATE resources SET tags = @tags WHERE id = @id";
    public const string UpdateWorkloadSignature = "UPDATE workloads SET signature = @sig WHERE id = @id";
    public const string CountDelivery = "SELECT COUNT(*) FROM deliveries WHERE workload = @wid AND cycle = @cycle";
    public const string InsertDelivery = "INSERT INTO deliveries (workload, cycle, at) VALUES (@wid, @cycle, @at)";
    public const string SelectAllDeliveries = "SELECT workload, cycle FROM deliveries";
    public const string SelectAuditRows = "SELECT seq, at, actor, event, workload, detail FROM audit WHERE seq < @before ORDER BY seq DESC LIMIT @limit";
    public const string InsertAudit = "INSERT INTO audit (at, actor, event, workload, detail) VALUES (@at, @actor, @event, @workload, @detail)";
    public const string MaxAuditSeq = "SELECT COALESCE(MAX(seq), 0) FROM audit";
    public const string SelectMeta = "SELECT value FROM meta WHERE key = @key";
    public const string SelectMetaByPrefix = "SELECT key, value FROM meta WHERE key LIKE @prefix";
    public const string CountWorkloads = "SELECT COUNT(*) FROM workloads";
    public const string SelectDemoTags = "SELECT tags FROM demo_tags WHERE id = @id";
    public const string UpdateDemoTags = "UPDATE demo_tags SET tags = @tags WHERE id = @id";

    public static DbCommand CreateCmd(DbConnection conn, DbTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (name, value) in parameters) { var p = cmd.CreateParameter(); p.ParameterName = name; p.Value = value ?? DBNull.Value; cmd.Parameters.Add(p); }
        return cmd;
    }

    public static int Exec(DbConnection conn, DbTransaction? tx, string sql, params (string Name, object? Value)[] p)
    { using var cmd = CreateCmd(conn, tx, sql, p); return cmd.ExecuteNonQuery(); }

    public static T? Scalar<T>(DbConnection conn, DbTransaction? tx, string sql, params (string Name, object? Value)[] p)
    { using var cmd = CreateCmd(conn, tx, sql, p); var v = cmd.ExecuteScalar(); return v is null or DBNull ? default : (T)Convert.ChangeType(v, typeof(T)); }

    public static List<T> Query<T>(DbConnection conn, DbTransaction? tx, string sql, Func<DbDataReader, T> map, params (string Name, object? Value)[] p)
    {
        using var cmd = CreateCmd(conn, tx, sql, p);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static WorkloadRow ReadWorkload(DbDataReader r) => new()
    {
        Id = r.GetString(0), Name = r.GetString(1), Sub = r.GetString(2), Revision = r.GetInt64(3), Signature = r.GetString(4),
        Team = r.IsDBNull(5) ? null : r.GetString(5), Classification = r.IsDBNull(6) ? null : r.GetString(6),
        Criticality = r.IsDBNull(7) ? null : r.GetString(7), Confirmed = r.IsDBNull(8) ? null : r.GetString(8),
        Reviewer = r.IsDBNull(9) ? null : r.GetString(9), ExclusionsJson = r.GetString(10)
    };

    public static ResourceRecord ReadResource(DbDataReader r)
    {
        var details = PostureDetails.ParseStored(r.GetString(5));
        return new ResourceRecord
        {
            Id = r.GetString(0), Workload = r.GetString(1), Name = r.GetString(2), Kind = r.GetString(3),
            Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(4)) ?? new(),
            Posture = details.PublicNetworkAccess, PostureDetails = details,
            Compute = ComputeProfile.Parse(r.IsDBNull(6) ? null : r.GetString(6))
        };
    }

    public static List<AuditEntry> ReadAuditRows(DbConnection c, DbTransaction? tx, long before, int limit) =>
        Query(c, tx, SelectAuditRows, r => new AuditEntry
        {
            Seq = r.GetInt64(0), At = r.GetString(1), Actor = r.GetString(2),
            Event = r.GetString(3), Workload = r.IsDBNull(4) ? null : r.GetString(4), Detail = r.GetString(5)
        }, ("@before", before), ("@limit", limit));

    public static List<string> ReadAllWorkloadIds(DbConnection c, DbTransaction? tx) => Query(c, tx, SelectAllWorkloadIds, r => r.GetString(0));
    public static WorkloadRow? ReadWorkloadRow(DbConnection c, DbTransaction? tx, string wid) => Query(c, tx, SelectWorkloadRow, ReadWorkload, ("@id", wid)).FirstOrDefault();
    public static List<ResourceRecord> ReadWorkloadMembers(DbConnection c, DbTransaction? tx, string wid) => Query(c, tx, SelectWorkloadMembers, ReadResource, ("@wid", wid));
    public static PlanRow? ReadPlan(DbConnection c, DbTransaction? tx, string pid) =>
        Query(c, tx, SelectPlan, r => new PlanRow { Id = r.GetString(0), Workload = r.GetString(1), Revision = r.GetInt64(2), Created = r.GetString(3), EntriesJson = r.GetString(4) }, ("@id", pid)).FirstOrDefault();

    public static List<(WorkloadRow Workload, List<ResourceRecord> Members)> ReadAllWorkloadsWithMembers(DbConnection c, DbTransaction? tx)
    {
        var workloads = Query(c, tx, SelectAllWorkloads, ReadWorkload);
        var map = workloads.ToDictionary(w => w.Id, _ => new List<ResourceRecord>(), StringComparer.Ordinal);
        if (workloads.Count > 0)
            foreach (var rec in Query(c, tx, SelectAllResources, ReadResource))
                if (map.TryGetValue(rec.Workload, out var list)) list.Add(rec);
        return workloads.Select(w => (w, map[w.Id])).ToList();
    }

    public static Dictionary<string, string> ReadMetaByPrefix(DbConnection c, DbTransaction? tx, string prefix) =>
        Query(c, tx, SelectMetaByPrefix, r => (r.GetString(0), r.GetString(1)), ("@prefix", prefix + "%")).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
    public static HashSet<(string Workload, string Cycle)> ReadAllDeliveries(DbConnection c, DbTransaction? tx) =>
        Query(c, tx, SelectAllDeliveries, r => (r.GetString(0), r.GetString(1))).ToHashSet();
    public static Dictionary<string, string> ReadAllSignatures(DbConnection c, DbTransaction? tx) =>
        Query(c, tx, SelectAllSignatures, r => (r.GetString(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);

    public static void InsertResourcesBulk(DbConnection conn, DbTransaction? tx, IEnumerable<ResourceInsert> rows)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = InsertResource;
        DbParameter P(string n) { var p = cmd.CreateParameter(); p.ParameterName = n; cmd.Parameters.Add(p); return p; }
        var (pId, pWid, pName, pKind, pTags, pPosture, pCompute) = (P("@id"), P("@wid"), P("@name"), P("@kind"), P("@tags"), P("@posture"), P("@compute"));
        cmd.Prepare();
        foreach (var row in rows)
        {
            pId.Value = row.Id; pWid.Value = row.Workload; pName.Value = row.Name; pKind.Value = row.Kind;
            pTags.Value = row.TagsJson; pPosture.Value = row.Posture; pCompute.Value = (object?)row.ComputeJson ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }
}

internal sealed class SqlLedgerTransaction(DbConnection conn, DbTransaction? tx, SqlDialect dialect) : ILedgerTransaction
{
    internal bool MutatedWorkloads { get; private set; }
    public void InsertMetaIfMissing(string key, string value) => SqlLedgerOps.Exec(conn, tx, dialect.InsertMetaIfMissing, ("@key", key), ("@value", value));
    public long GetMaxAuditSeq() => SqlLedgerOps.Scalar<long>(conn, tx, SqlLedgerOps.MaxAuditSeq);
    public void WriteAudit(string actor, string evt, string? workload, object detail) =>
        SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.InsertAudit, ("@at", LedgerDatabase.NowIso()), ("@actor", actor), ("@event", evt), ("@workload", workload), ("@detail", CanonicalJson.Dump(detail)));
    public List<AuditEntry> GetAuditRows(long before, int limit = 100) => SqlLedgerOps.ReadAuditRows(conn, tx, before, limit);
    public List<string> GetAllWorkloadIdsOrderedByName() => SqlLedgerOps.ReadAllWorkloadIds(conn, tx);
    public WorkloadRow? GetWorkloadRow(string wid) => SqlLedgerOps.ReadWorkloadRow(conn, tx, wid);
    public List<ResourceRecord> GetWorkloadMembers(string wid) => SqlLedgerOps.ReadWorkloadMembers(conn, tx, wid);
    public string? GetMeta(string key) => SqlLedgerOps.Scalar<string>(conn, tx, SqlLedgerOps.SelectMeta, ("@key", key));
    public void SetMeta(string key, string value) => SqlLedgerOps.Exec(conn, tx, dialect.UpsertMeta, ("@key", key), ("@value", value));
    public void DeleteAllResources() { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.DeleteAllResources); }
    public string? GetWorkloadSignature(string wid) => SqlLedgerOps.Scalar<string>(conn, tx, SqlLedgerOps.SelectWorkloadSignature, ("@id", wid));
    public Dictionary<string, string> GetAllWorkloadSignatures() => SqlLedgerOps.ReadAllSignatures(conn, tx);
    public void InsertWorkload(string id, string name, string sub, long revision, string signature)
    { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.InsertWorkload, ("@id", id), ("@name", name), ("@sub", sub), ("@rev", revision), ("@sig", signature)); }
    public void UpdateWorkloadSignatureAndInvalidate(string id, long revision, string signature)
    { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateWorkloadSignatureAndInvalidate, ("@rev", revision), ("@sig", signature), ("@id", id)); }
    public void InsertResource(string id, string workload, string name, string kind, string tagsJson, string posture, string? computeJson = null)
    { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.InsertResource, ("@id", id), ("@wid", workload), ("@name", name), ("@kind", kind), ("@tags", tagsJson), ("@posture", posture), ("@compute", computeJson)); }
    public void InsertResourcesBulk(IEnumerable<ResourceInsert> rows) { MutatedWorkloads = true; SqlLedgerOps.InsertResourcesBulk(conn, tx, rows); }
    public void DeleteOrphanWorkloads() { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.DeleteOrphanWorkloads); }
    public void UpdateWorkloadRedirect(string id, string team, long revision)
    { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateWorkloadRedirect, ("@team", team), ("@rev", revision), ("@id", id)); }
    public void UpdateWorkloadConfirm(string id, string team, string classification, string criticality, string exclusionsJson, string confirmedAt, string reviewer, long revision)
    { MutatedWorkloads = true; SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateWorkloadConfirm, ("@team", team), ("@cls", classification), ("@crit", criticality), ("@excl", exclusionsJson), ("@now", confirmedAt), ("@actor", reviewer), ("@rev", revision), ("@id", id)); }
    public void InsertPlan(string id, string workload, long revision, string created, string entriesJson) =>
        SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.InsertPlan, ("@id", id), ("@wid", workload), ("@rev", revision), ("@created", created), ("@entries", entriesJson));
    public PlanRow? GetPlan(string pid) => SqlLedgerOps.ReadPlan(conn, tx, pid);
    public void UpdateResourceTagsAndWorkloadSignature(string resourceId, string tagsJson, string workloadId, string signature)
    {
        MutatedWorkloads = true;
        SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateResourceTags, ("@tags", tagsJson), ("@id", resourceId));
        SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateWorkloadSignature, ("@sig", signature), ("@id", workloadId));
    }
    public bool HasDelivery(string workloadId, string cycle) => SqlLedgerOps.Scalar<long>(conn, tx, SqlLedgerOps.CountDelivery, ("@wid", workloadId), ("@cycle", cycle)) > 0;
    public void InsertDelivery(string workloadId, string cycle, string at) => SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.InsertDelivery, ("@wid", workloadId), ("@cycle", cycle), ("@at", at));
    public void UpsertDemoTagsIfMissing(string resourceId, string tagsJson) => SqlLedgerOps.Exec(conn, tx, dialect.UpsertDemoTagsIfMissing, ("@id", resourceId), ("@tags", tagsJson));
    public string? GetDemoTags(string resourceId) => SqlLedgerOps.Scalar<string>(conn, tx, SqlLedgerOps.SelectDemoTags, ("@id", resourceId));
    public void UpdateDemoTags(string resourceId, string tagsJson) => SqlLedgerOps.Exec(conn, tx, SqlLedgerOps.UpdateDemoTags, ("@tags", tagsJson), ("@id", resourceId));
    public Dictionary<string, string> GetMetaByPrefix(string prefix) => SqlLedgerOps.ReadMetaByPrefix(conn, tx, prefix);
    public HashSet<(string Workload, string Cycle)> GetAllDeliveries() => SqlLedgerOps.ReadAllDeliveries(conn, tx);
}
