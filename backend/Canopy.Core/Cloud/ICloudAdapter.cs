using System.Text.Json.Serialization;
using Canopy.Core.Inventory;

namespace Canopy.Core.Cloud;

public sealed class CloudResource
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("resourceGroup")]
    public string ResourceGroup { get; set; } = string.Empty;

    [JsonPropertyName("subscriptionId")]
    public string SubscriptionId { get; set; } = string.Empty;

    [JsonPropertyName("tags")]
    public Dictionary<string, string>? Tags { get; set; }

    [JsonPropertyName("publicNetworkAccess")]
    public string? PublicNetworkAccess { get; set; }

    [JsonPropertyName("privateEndpointCount")]
    public int? PrivateEndpointCount { get; set; }

    [JsonPropertyName("networkAclDefaultAction")]
    public string? NetworkAclDefaultAction { get; set; }

    [JsonPropertyName("defenderRecommendations")]
    public int? DefenderRecommendations { get; set; }

    [JsonPropertyName("postureProvenance")]
    public List<string>? PostureProvenance { get; set; }

    /// <summary>Compute catalogue (runtimes, images, network path). Null for non-compute resources.</summary>
    [JsonIgnore]
    public ComputeProfile? Compute { get; set; }

    /// <summary>
    /// True when compute discovery ran but failed this scan. The ledger then keeps the previously stored
    /// compute profile so a transient Resource Graph error does not invalidate team confirmations.
    /// </summary>
    [JsonIgnore]
    public bool ComputeUnavailable { get; set; }
}

public interface ICloudAdapter
{
    IAsyncEnumerable<CloudResource> InventoryAsync(CancellationToken ct = default);
    Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default);
    Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default);
}

public static class TagHelpers
{
    public static string? GetTag(IReadOnlyDictionary<string, string>? tags, string key)
    {
        if (tags is null)
        {
            return null;
        }

        foreach (var kvp in tags)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value;
            }
        }

        return null;
    }

    public static Dictionary<string, string> MergeTags(
        IReadOnlyDictionary<string, string> existing,
        IReadOnlyDictionary<string, string> changes)
    {
        var changeKeys = new HashSet<string>(changes.Keys, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kvp in existing)
        {
            if (!changeKeys.Contains(kvp.Key))
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        foreach (var kvp in changes)
        {
            result[kvp.Key] = kvp.Value;
        }

        return result;
    }
}

public static class ResourceIdValidator
{
    private static readonly char[] ForbiddenChars = ['%', '?', '#', '\\'];

    public static string CheckedId(string rid, IReadOnlyCollection<string> subscriptions)
    {
        if (string.IsNullOrEmpty(rid))
        {
            throw new ArgumentException("Resource outside allowed Azure scope");
        }

        var parts = rid.Split('/');
        if (parts.Length < 9
            || !string.IsNullOrEmpty(parts[0])
            || !string.Equals(parts[1], "subscriptions", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(parts[3], "resourcegroups", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(parts[5], "providers", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(parts[2], out var subGuid)
            || !subscriptions.Contains(subGuid.ToString("D").ToLowerInvariant()))
        {
            throw new ArgumentException("Resource outside allowed Azure scope");
        }

        for (var i = 1; i < parts.Length; i++)
        {
            var p = parts[i];
            if (string.IsNullOrEmpty(p) || p is "." or ".." || p.IndexOfAny(ForbiddenChars) >= 0)
            {
                throw new ArgumentException("Resource outside allowed Azure scope");
            }
        }

        return rid.ToLowerInvariant();
    }
}
