using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;

namespace Canopy.Core.Cloud;

public interface IArmTokenProvider { Task<string> GetTokenAsync(CancellationToken ct = default); }

public sealed class ManagedIdentityTokenProvider : IArmTokenProvider
{
    private readonly TokenCredential _credential;
    private readonly string _scope;

    public ManagedIdentityTokenProvider(string? managedIdentityClientId, string armBaseUrl = AzureCloudAdapter.DefaultArmBaseUrl)
    {
        _credential = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new ManagedIdentityCredential() : new ManagedIdentityCredential(managedIdentityClientId);
        _scope = armBaseUrl.TrimEnd('/') + "/.default";
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default) =>
        (await _credential.GetTokenAsync(new TokenRequestContext([_scope]), ct)).Token;
}

public sealed class AzureCloudAdapter : ICloudAdapter
{
    public const string DefaultArmBaseUrl = "https://management.azure.com";
    public const string TagApiVersion = "2021-04-01";
    public const string ResourceGraphApiVersion = "2022-10-01";
    public const string ResourceGraphQuery =
        "Resources | project id, name, type, resourceGroup, subscriptionId, tags, " +
        "publicNetworkAccess=tostring(properties.publicNetworkAccess), " +
        "privateEndpointCount=array_length(properties.privateEndpointConnections), " +
        "networkAclDefaultAction=tostring(properties.networkAcls.defaultAction) | order by id asc";
    public const string DefenderAssessmentsQuery =
        "SecurityResources | where type =~ 'microsoft.security/assessments' " +
        "| where properties.status.code == 'Unhealthy' " +
        "| extend resourceId=tolower(coalesce(tostring(properties.resourceDetails.Id), tostring(properties.resourceDetails.id), tostring(properties.resourceDetails.ResourceId))) " +
        "| where isnotempty(resourceId) | summarize recommendationCount=count() by resourceId | order by resourceId asc";

    private readonly IReadOnlyList<string> _subscriptions;
    private readonly IArmTokenProvider _tokenProvider;
    private readonly HttpClient _http;
    private readonly string _armBaseUrl;
    private readonly bool _enableDefender;
    private readonly bool _enableCompute;

    public AzureCloudAdapter(
        CanopyConfig cfg, HttpClient? httpClient = null, IArmTokenProvider? tokenProvider = null,
        string? armBaseUrl = null, bool? enableDefenderEnrichment = null, bool? enableComputeDiscovery = null)
    {
        _subscriptions = cfg.Subscriptions;
        _armBaseUrl = (armBaseUrl ?? DefaultArmBaseUrl).TrimEnd('/');
        _tokenProvider = tokenProvider ?? new ManagedIdentityTokenProvider(cfg.ManagedIdentityClientId, _armBaseUrl);
        _http = httpClient ?? CreateDefaultHttpClient();
        _enableDefender = enableDefenderEnrichment ?? string.Equals(cfg.Mode, "azure", StringComparison.OrdinalIgnoreCase);
        _enableCompute = enableComputeDiscovery ?? string.Equals(cfg.Mode, "azure", StringComparison.OrdinalIgnoreCase);
    }

    public static HttpClient CreateDefaultHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(35) };

    public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var url = $"{_armBaseUrl}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}";
        var buffers = _enableDefender || _enableCompute;
        var resources = new List<CloudResource>();

        await foreach (var item in QueryGraphPagesAsync(url, ResourceGraphQuery, checkTruncated: true, ct))
        {
            if (item.Deserialize<CloudResource>() is not { } res) continue;
            res.PostureProvenance = [PostureDetails.SourceResourceGraph];
            if (buffers) resources.Add(res);
            else yield return res;
        }

        if (!buffers) yield break;

        Dictionary<string, int>? defenderCounts = null;
        Dictionary<string, ComputeProfile>? compute = null;
        if (resources.Count > 0)
        {
            // Run Defender enrichment and all 7 compute queries concurrently.
            var defTask = _enableDefender ? TryFetchDefenderAsync(url, ct) : Task.FromResult<Dictionary<string, int>?>(null);
            var compTask = _enableCompute ? TryDiscoverComputeAsync(url, ct) : Task.FromResult<Dictionary<string, ComputeProfile>?>(null);
            await Task.WhenAll(defTask, compTask);
            defenderCounts = defTask.Result;
            compute = compTask.Result;
        }

        foreach (var resource in resources)
        {
            var key = (resource.Id ?? string.Empty).ToLowerInvariant();
            if (compute is not null && compute.TryGetValue(key, out var profile)) resource.Compute = profile;
            else if (_enableCompute && compute is null) resource.ComputeUnavailable = true;

            if (_enableDefender)
            {
                if (defenderCounts is { Count: > 0 })
                {
                    resource.DefenderRecommendations = defenderCounts.TryGetValue(key, out var c) ? c : 0;
                    resource.PostureProvenance = [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud];
                }
                else
                {
                    resource.DefenderRecommendations = null;
                    resource.PostureProvenance = [PostureDetails.SourceResourceGraph];
                }
            }
            yield return resource;
        }
    }

    private async IAsyncEnumerable<JsonElement> QueryGraphPagesAsync(
        string url, string query, bool checkTruncated, [EnumeratorCancellation] CancellationToken ct)
    {
        var options = new Dictionary<string, object> { ["resultFormat"] = "objectArray", ["$top"] = 1000 };
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var payload = new Dictionary<string, object> { ["subscriptions"] = _subscriptions, ["query"] = query, ["options"] = options };
            using var doc = await CallAsync(HttpMethod.Post, url, payload, ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new UpstreamAzureException("Azure Resource Graph response missing data array");

            foreach (var item in data.EnumerateArray()) yield return item.Clone();

            var skipToken = doc.RootElement.TryGetProperty("$skipToken", out var tok) && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null;
            if (string.IsNullOrEmpty(skipToken))
            {
                if (checkTruncated && doc.RootElement.TryGetProperty("resultTruncated", out var trunc)
                    && (trunc.ValueKind == JsonValueKind.True || (trunc.ValueKind == JsonValueKind.String && string.Equals(trunc.GetString(), "true", StringComparison.OrdinalIgnoreCase))))
                    throw new UpstreamAzureException("Azure returned an incomplete snapshot");
                yield break;
            }

            if (!seenTokens.Add(skipToken)) throw new UpstreamAzureException("Azure repeated a pagination token");
            options = new Dictionary<string, object>(options) { ["$skipToken"] = skipToken };
        }
    }

    private async Task<List<JsonElement>> CollectQueryAsync(string url, string query, CancellationToken ct)
    {
        var list = new List<JsonElement>();
        await foreach (var item in QueryGraphPagesAsync(url, query, checkTruncated: false, ct)) list.Add(item);
        return list;
    }

    private async Task<Dictionary<string, ComputeProfile>?> TryDiscoverComputeAsync(string url, CancellationToken ct)
    {
        try
        {
            var rows = await Task.WhenAll(ComputeDiscovery.AllQueries.Select(q => CollectQueryAsync(url, q, ct)));
            return ComputeDiscovery.Build(rows[0], rows[1], rows[2], rows[3], rows[4], rows[5], rows[6]);
        }
        catch (Exception ex) when (ex is UpstreamAzureException or JsonException or InvalidOperationException) { return null; }
    }

    private async Task<Dictionary<string, int>?> TryFetchDefenderAsync(string url, CancellationToken ct)
    {
        try
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            await foreach (var item in QueryGraphPagesAsync(url, DefenderAssessmentsQuery, checkTruncated: false, ct))
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var rid = (item.TryGetProperty("resourceId", out var p) || item.TryGetProperty("id", out p)) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                if (string.IsNullOrWhiteSpace(rid)) continue;

                var count = (item.TryGetProperty("recommendationCount", out var c) || item.TryGetProperty("count_", out c)) && c.TryGetInt32(out var n) ? n : 0;
                if (count >= 0)
                {
                    var key = rid.Trim().ToLowerInvariant();
                    counts[key] = counts.TryGetValue(key, out var prev) ? prev + count : count;
                }
            }
            return counts.Count > 0 ? counts : null;
        }
        catch (Exception ex) when (ex is UpstreamAzureException or JsonException or InvalidOperationException) { return null; }
    }

    public string BuildTagsUrl(string resourceId)
    {
        ResourceIdValidator.CheckedId(resourceId, _subscriptions);
        return $"{_armBaseUrl}{string.Join("/", resourceId.Split('/').Select(Uri.EscapeDataString))}/providers/Microsoft.Resources/tags/default?api-version={TagApiVersion}";
    }

    public async Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default)
    {
        using var doc = await CallAsync(HttpMethod.Get, BuildTagsUrl(resourceId), null, ct);
        return doc.RootElement.TryGetProperty("properties", out var props)
            && props.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object
            ? tags.Deserialize<Dictionary<string, string>>() ?? new() : new();
    }

    public async Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        using var _ = await CallAsync(HttpMethod.Patch, BuildTagsUrl(resourceId),
            new { operation = "Merge", properties = new { tags = changes } }, ct);
    }

    private async Task<JsonDocument> CallAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        var token = await _tokenProvider.GetTokenAsync(ct);
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new UpstreamAzureException("ARM request failed", ex); }

        using (res)
        {
            if ((int)res.StatusCode is < 200 or >= 300) throw new UpstreamAzureException($"ARM returned HTTP {(int)res.StatusCode}");
            var content = await res.Content.ReadAsStringAsync(ct);
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(content) ? "{}" : content);
        }
    }
}

public static class CloudAdapterFactory
{
    public static ICloudAdapter Create(LedgerDatabase database, CanopyConfig cfg) =>
        cfg.Mode == "demo" ? new DemoCloudAdapter(database, cfg) : new AzureCloudAdapter(cfg);
}
