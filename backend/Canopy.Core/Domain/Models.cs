using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Canopy.Core.Data;
using Canopy.Core.Inventory;

namespace Canopy.Core.Domain;

public sealed class ConflictException(string message) : Exception(message);
public sealed class ForbiddenException(string message) : Exception(message);
public sealed class UnauthorizedException(string message) : Exception(message);
public sealed class NotFoundException(string message) : Exception(message);
public sealed class ValidationException(string message) : Exception(message);
public sealed class UpstreamAzureException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PostureDetails
{
    public const string SourceResourceGraph = "Resource Graph";
    public const string SourceDefenderForCloud = "Defender for Cloud";

    [JsonPropertyName("publicNetworkAccess")] public string PublicNetworkAccess { get; set; } = "Unknown";
    [JsonPropertyName("privateEndpointCount")] public int? PrivateEndpointCount { get; set; }
    [JsonPropertyName("networkAclDefaultAction")] public string NetworkAclDefaultAction { get; set; } = "Unknown";
    [JsonPropertyName("defenderRecommendations")] public int? DefenderRecommendations { get; set; }
    [JsonPropertyName("provenance")] public List<string> Provenance { get; set; } = new();

    public static string NormalizePublicNetworkAccess(string? value) => NormalizeToken(value, "Enabled", "Disabled", "Unknown");
    public static string NormalizeNetworkAclDefaultAction(string? value) => NormalizeToken(value, "Allow", "Deny", "Not applicable", "Unknown");

    private static string NormalizeToken(string? value, params string[] canonical)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unknown";
        var trimmed = value.Trim();
        foreach (var c in canonical)
            if (string.Equals(trimmed, c, StringComparison.OrdinalIgnoreCase)) return c;
        return trimmed;
    }

    public static List<string> NormalizeProvenance(IEnumerable<string>? provenance, bool hasDefenderSignal)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (provenance is not null)
        {
            foreach (var source in provenance)
                if (!string.IsNullOrWhiteSpace(source) && seen.Add(source.Trim()))
                    list.Add(source.Trim());
        }

        if (list.Count == 0)
        {
            list.Add(SourceResourceGraph);
            if (hasDefenderSignal) list.Add(SourceDefenderForCloud);
        }
        return list;
    }

    public static PostureDetails Create(
        string? publicNetworkAccess,
        int? privateEndpointCount = null,
        string? networkAclDefaultAction = null,
        int? defenderRecommendations = null,
        IEnumerable<string>? provenance = null)
    {
        var pe = privateEndpointCount is >= 0 ? privateEndpointCount : null;
        var def = defenderRecommendations is >= 0 ? defenderRecommendations : null;
        return new PostureDetails
        {
            PublicNetworkAccess = NormalizePublicNetworkAccess(publicNetworkAccess),
            PrivateEndpointCount = pe,
            NetworkAclDefaultAction = NormalizeNetworkAclDefaultAction(networkAclDefaultAction),
            DefenderRecommendations = def,
            Provenance = NormalizeProvenance(provenance, def.HasValue)
        };
    }

    public static PostureDetails FromLegacy(string? rawPosture) =>
        Create(rawPosture, null, "Unknown", null, [SourceResourceGraph]);

    private static readonly JsonWriterOptions PostureWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string SerializeForStorage(PostureDetails details)
    {
        var n = Create(details.PublicNetworkAccess, details.PrivateEndpointCount,
            details.NetworkAclDefaultAction, details.DefenderRecommendations, details.Provenance);
        var buf = new ArrayBufferWriter<byte>(192);
        using (var w = new Utf8JsonWriter(buf, PostureWriterOptions))
        {
            w.WriteStartObject();
            if (n.DefenderRecommendations.HasValue) w.WriteNumber("defenderRecommendations", n.DefenderRecommendations.Value);
            else w.WriteNull("defenderRecommendations");
            w.WriteString("networkAclDefaultAction", n.NetworkAclDefaultAction);
            if (n.PrivateEndpointCount.HasValue) w.WriteNumber("privateEndpointCount", n.PrivateEndpointCount.Value);
            else w.WriteNull("privateEndpointCount");
            w.WriteStartArray("provenance");
            foreach (var p in n.Provenance) w.WriteStringValue(p);
            w.WriteEndArray();
            w.WriteString("publicNetworkAccess", n.PublicNetworkAccess);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    public static PostureDetails ParseStored(string? stored)
    {
        if (!string.IsNullOrWhiteSpace(stored) && stored.TrimStart().StartsWith('{'))
        {
            try
            {
                if (JsonSerializer.Deserialize<PostureDetails>(stored) is { } p)
                    return Create(p.PublicNetworkAccess, p.PrivateEndpointCount, p.NetworkAclDefaultAction, p.DefenderRecommendations, p.Provenance);
            }
            catch (JsonException) { }
        }
        return FromLegacy(stored);
    }
}

public sealed class ResourceRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("workload")] public string Workload { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("tags")] public Dictionary<string, string> Tags { get; set; } = new();
    [JsonPropertyName("posture")] public string Posture { get; set; } = "Unknown";
    [JsonPropertyName("postureDetails")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PostureDetails? PostureDetails { get; set; }
    [JsonPropertyName("compute")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ComputeProfile? Compute { get; set; }
}

public sealed class WorkloadView
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("sub")] public string Sub { get; set; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; set; }
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
    [JsonPropertyName("team")] public string? Team { get; set; }
    [JsonPropertyName("classification")] public string? Classification { get; set; }
    [JsonPropertyName("criticality")] public string? Criticality { get; set; }
    [JsonPropertyName("confirmed")] public string? Confirmed { get; set; }
    [JsonPropertyName("reviewer")] public string? Reviewer { get; set; }
    [JsonPropertyName("exclusions")] public List<string> Exclusions { get; set; } = new();
    [JsonPropertyName("members")] public List<ResourceRecord> Members { get; set; } = new();
    [JsonPropertyName("matches")] public List<ResourceRecord> Matches { get; set; } = new();
    [JsonPropertyName("evidence")] public Dictionary<string, Dictionary<string, int>> Evidence { get; set; } = new();
    [JsonPropertyName("conflicts")] public List<string> Conflicts { get; set; } = new();
    [JsonPropertyName("suggestedOwner")] public string? SuggestedOwner { get; set; }
    [JsonPropertyName("suggestedClassification")] public string? SuggestedClassification { get; set; }
    [JsonPropertyName("suggestedCriticality")] public string? SuggestedCriticality { get; set; }
    [JsonPropertyName("assigned")] public string? Assigned { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonPropertyName("risk")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public WorkloadRisk? Risk { get; set; }
}

public sealed class WorkloadsListResponse
{
    [JsonPropertyName("items")] public List<WorkloadView> Items { get; set; } = new();
    [JsonPropertyName("query")] public string Query { get; set; } = string.Empty;
    [JsonPropertyName("queue")] public string Queue { get; set; } = string.Empty;
    [JsonPropertyName("counts")] public Dictionary<string, int> Counts { get; set; } = new();
    [JsonPropertyName("lastScan")] public string? LastScan { get; set; }
}

public sealed class PlanEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("unavailable")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Unavailable { get; set; }
    [JsonPropertyName("changes")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string?[]>? Changes { get; set; }
    [JsonPropertyName("expected")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string?>? Expected { get; set; }
}

public sealed class PlanPreviewResponse
{
    [JsonPropertyName("planId")] public string PlanId { get; set; } = string.Empty;
    [JsonPropertyName("workload")] public WorkloadView Workload { get; set; } = new();
    [JsonPropertyName("entries")] public List<PlanEntry> Entries { get; set; } = new();
}

public sealed class ApplyOutcome
{
    [JsonPropertyName("resourceId")] public string ResourceId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = string.Empty;
}

public sealed class ApplyPlanResponse
{
    [JsonPropertyName("planId")] public string PlanId { get; set; } = string.Empty;
    [JsonPropertyName("workload")] public WorkloadView Workload { get; set; } = new();
    [JsonPropertyName("results")] public List<ApplyOutcome> Results { get; set; } = new();
}

public sealed class AuditEntry
{
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("at")] public string At { get; set; } = string.Empty;
    [JsonPropertyName("actor")] public string Actor { get; set; } = string.Empty;
    [JsonPropertyName("event")] public string Event { get; set; } = string.Empty;
    [JsonPropertyName("workload")] public string? Workload { get; set; }
    [JsonPropertyName("detail")] public string Detail { get; set; } = string.Empty;
}

public sealed class AuditResponse
{
    [JsonPropertyName("rows")] public List<AuditEntry> Rows { get; set; } = new();
    [JsonPropertyName("hasMore")] public bool HasMore { get; set; }
    [JsonPropertyName("nextBefore")] public long? NextBefore { get; set; }
}

public sealed class ReviewRequest
{
    [JsonPropertyName("action")] public string Action { get; set; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; set; }
    [JsonPropertyName("team")] public string? Team { get; set; }
    [JsonPropertyName("classification")] public string? Classification { get; set; }
    [JsonPropertyName("criticality")] public string? Criticality { get; set; }
    [JsonPropertyName("exclude")] public List<string>? Exclude { get; set; }
}

public sealed class NotificationResult
{
    [JsonPropertyName("workloadId")] public string WorkloadId { get; set; } = string.Empty;
    [JsonPropertyName("state")] public string State { get; set; } = string.Empty;
}
