using Canopy.Core.Config;
using Canopy.Core.Domain;

namespace Canopy.Core.Data;

public sealed class WorkloadRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sub { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Signature { get; set; } = string.Empty;
    public string? Team { get; set; }
    public string? Classification { get; set; }
    public string? Criticality { get; set; }
    public string? Confirmed { get; set; }
    public string? Reviewer { get; set; }
    public string ExclusionsJson { get; set; } = "[]";
}

public sealed class PlanRow
{
    public string Id { get; set; } = string.Empty;
    public string Workload { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Created { get; set; } = string.Empty;
    public string EntriesJson { get; set; } = "[]";
}

public readonly record struct ResourceInsert(
    string Id, string Workload, string Name, string Kind, string TagsJson, string Posture, string? ComputeJson);

public interface ILedgerTransaction
{
    long GetMaxAuditSeq();
    void WriteAudit(string actor, string evt, string? workload, object detail);
    List<AuditEntry> GetAuditRows(long before, int limit = 100);
    List<string> GetAllWorkloadIdsOrderedByName();
    WorkloadRow? GetWorkloadRow(string wid);
    List<ResourceRecord> GetWorkloadMembers(string wid);
    string? GetMeta(string key);
    void SetMeta(string key, string value);
    void DeleteAllResources();
    string? GetWorkloadSignature(string wid);
    void InsertWorkload(string id, string name, string sub, long revision, string signature);
    void UpdateWorkloadSignatureAndInvalidate(string id, long revision, string signature);
    void InsertResource(string id, string workload, string name, string kind, string tagsJson, string posture, string? computeJson = null);
    void DeleteOrphanWorkloads();
    void UpdateWorkloadRedirect(string id, string team, long revision);
    void UpdateWorkloadConfirm(string id, string team, string classification, string criticality, string exclusionsJson, string confirmedAt, string reviewer, long revision);
    void InsertPlan(string id, string workload, long revision, string created, string entriesJson);
    PlanRow? GetPlan(string pid);
    void UpdateResourceTagsAndWorkloadSignature(string resourceId, string tagsJson, string workloadId, string signature);
    bool HasDelivery(string workloadId, string cycle);
    void InsertDelivery(string workloadId, string cycle, string at);
    void UpsertDemoTagsIfMissing(string resourceId, string tagsJson);
    string? GetDemoTags(string resourceId);
    void UpdateDemoTags(string resourceId, string tagsJson);

    Dictionary<string, string> GetAllWorkloadSignatures()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in GetAllWorkloadIdsOrderedByName())
            if (GetWorkloadSignature(id) is { } sig) map[id] = sig;
        return map;
    }

    void InsertResourcesBulk(IEnumerable<ResourceInsert> rows)
    {
        foreach (var r in rows) InsertResource(r.Id, r.Workload, r.Name, r.Kind, r.TagsJson, r.Posture, r.ComputeJson);
    }

    Dictionary<string, string> GetMetaByPrefix(string prefix) => new(StringComparer.Ordinal);
    HashSet<(string Workload, string Cycle)> GetAllDeliveries() => [];
}

public interface ILedgerRepository : IDisposable
{
    string ProviderName { get; }
    void Initialise(CanopyConfig cfg);
    Task<bool> CheckHealthAsync(CancellationToken ct = default);
    string GetOrCreateSessionKey();
    long GetWorkloadCount();
    string? GetMeta(string key);
    Task RunInTransactionAsync(Func<ILedgerTransaction, Task> action, CancellationToken ct = default);
    Task<T> RunInTransactionAsync<T>(Func<ILedgerTransaction, Task<T>> action, CancellationToken ct = default);
    T RunInTransaction<T>(Func<ILedgerTransaction, T> action);
    void RunInTransaction(Action<ILedgerTransaction> action);
    long GetMaxAuditSeq();
    List<AuditEntry> GetAuditRows(long before, int limit = 100);
    List<string> GetAllWorkloadIdsOrderedByName();
    WorkloadRow? GetWorkloadRow(string wid);
    List<ResourceRecord> GetWorkloadMembers(string wid);
    PlanRow? GetPlan(string pid);
    void UpsertDemoTagsIfMissing(string resourceId, string tagsJson);
    string? GetDemoTags(string resourceId);
    void UpdateDemoTags(string resourceId, string tagsJson);

    List<(WorkloadRow Workload, List<ResourceRecord> Members)> GetAllWorkloadsWithMembers()
    {
        var list = new List<(WorkloadRow, List<ResourceRecord>)>();
        foreach (var id in GetAllWorkloadIdsOrderedByName())
            if (GetWorkloadRow(id) is { } row) list.Add((row, GetWorkloadMembers(id)));
        return list;
    }

    HashSet<(string Workload, string Cycle)> GetAllDeliveries() => [];
    Dictionary<string, string> GetMetaByPrefix(string prefix) => new(StringComparer.Ordinal);
    string? GetCacheStamp() => null;
    string? GetDeliveryCacheStamp() => GetCacheStamp();
}
