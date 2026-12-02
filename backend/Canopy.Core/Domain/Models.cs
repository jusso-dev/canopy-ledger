using System.Text.Json.Serialization;

namespace Canopy.Core.Domain;

public sealed class ConflictException(string message) : Exception(message);

public sealed class ForbiddenException(string message) : Exception(message);

public sealed class UnauthorizedException(string message) : Exception(message);

public sealed class NotFoundException(string message) : Exception(message);

public sealed class ValidationException(string message) : Exception(message);

public sealed class UpstreamAzureException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class ResourceRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("workload")]
    public string Workload { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("tags")]
    public Dictionary<string, string> Tags { get; set; } = new();

    [JsonPropertyName("posture")]
    public string Posture { get; set; } = "Unknown";
}

public sealed class WorkloadView
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("sub")]
    public string Sub { get; set; } = string.Empty;

    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = string.Empty;

    [JsonPropertyName("team")]
    public string? Team { get; set; }

    [JsonPropertyName("classification")]
    public string? Classification { get; set; }

    [JsonPropertyName("criticality")]
    public string? Criticality { get; set; }

    [JsonPropertyName("confirmed")]
    public string? Confirmed { get; set; }

    [JsonPropertyName("reviewer")]
    public string? Reviewer { get; set; }

    [JsonPropertyName("exclusions")]
    public List<string> Exclusions { get; set; } = new();

    [JsonPropertyName("members")]
    public List<ResourceRecord> Members { get; set; } = new();

    [JsonPropertyName("matches")]
    public List<ResourceRecord> Matches { get; set; } = new();

    [JsonPropertyName("evidence")]
    public Dictionary<string, Dictionary<string, int>> Evidence { get; set; } = new();

    [JsonPropertyName("conflicts")]
    public List<string> Conflicts { get; set; } = new();

    [JsonPropertyName("suggestedOwner")]
    public string? SuggestedOwner { get; set; }

    [JsonPropertyName("suggestedClassification")]
    public string? SuggestedClassification { get; set; }

    [JsonPropertyName("suggestedCriticality")]
    public string? SuggestedCriticality { get; set; }

    [JsonPropertyName("assigned")]
    public string? Assigned { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;
}

public sealed class WorkloadsListResponse
{
    [JsonPropertyName("items")]
    public List<WorkloadView> Items { get; set; } = new();

    [JsonPropertyName("query")]
    public string Query { get; set; } = string.Empty;

    [JsonPropertyName("queue")]
    public string Queue { get; set; } = string.Empty;

    [JsonPropertyName("counts")]
    public Dictionary<string, int> Counts { get; set; } = new();

    [JsonPropertyName("lastScan")]
    public string? LastScan { get; set; }
}

public sealed class PlanEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("unavailable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unavailable { get; set; }

    [JsonPropertyName("changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string?[]>? Changes { get; set; }

    [JsonPropertyName("expected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string?>? Expected { get; set; }
}

public sealed class PlanPreviewResponse
{
    [JsonPropertyName("planId")]
    public string PlanId { get; set; } = string.Empty;

    [JsonPropertyName("workload")]
    public WorkloadView Workload { get; set; } = new();

    [JsonPropertyName("entries")]
    public List<PlanEntry> Entries { get; set; } = new();
}

public sealed class ApplyOutcome
{
    [JsonPropertyName("resourceId")]
    public string ResourceId { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;
}

public sealed class ApplyPlanResponse
{
    [JsonPropertyName("planId")]
    public string PlanId { get; set; } = string.Empty;

    [JsonPropertyName("workload")]
    public WorkloadView Workload { get; set; } = new();

    [JsonPropertyName("results")]
    public List<ApplyOutcome> Results { get; set; } = new();
}

public sealed class AuditEntry
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("at")]
    public string At { get; set; } = string.Empty;

    [JsonPropertyName("actor")]
    public string Actor { get; set; } = string.Empty;

    [JsonPropertyName("event")]
    public string Event { get; set; } = string.Empty;

    [JsonPropertyName("workload")]
    public string? Workload { get; set; }

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = string.Empty;
}

public sealed class AuditResponse
{
    [JsonPropertyName("rows")]
    public List<AuditEntry> Rows { get; set; } = new();

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }

    [JsonPropertyName("nextBefore")]
    public long? NextBefore { get; set; }
}

public sealed class ReviewRequest
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("team")]
    public string? Team { get; set; }

    [JsonPropertyName("classification")]
    public string? Classification { get; set; }

    [JsonPropertyName("criticality")]
    public string? Criticality { get; set; }

    [JsonPropertyName("exclude")]
    public List<string>? Exclude { get; set; }
}

public sealed class NotificationResult
{
    [JsonPropertyName("workloadId")]
    public string WorkloadId { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;
}
