using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;

namespace Canopy.Core.Cloud;

public interface IArmTokenProvider
{
    Task<string> GetTokenAsync(CancellationToken ct = default);
}

public sealed class ManagedIdentityTokenProvider : IArmTokenProvider
{
    private readonly TokenCredential _credential;
    private readonly string _scope;

    public ManagedIdentityTokenProvider(string? managedIdentityClientId, string armBaseUrl = AzureCloudAdapter.DefaultArmBaseUrl)
    {
        _credential = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new ManagedIdentityCredential()
            : new ManagedIdentityCredential(managedIdentityClientId);
        _scope = armBaseUrl.TrimEnd('/') + "/.default";
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        var token = await _credential.GetTokenAsync(new TokenRequestContext([_scope]), ct);
        return token.Token;
    }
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
        "| where isnotempty(resourceId) " +
        "| summarize recommendationCount=count() by resourceId " +
        "| order by resourceId asc";

    private readonly IReadOnlyList<string> _subscriptions;
    private readonly IArmTokenProvider _tokenProvider;
    private readonly HttpClient _http;
    private readonly string _armBaseUrl;
    private readonly bool _enableDefenderEnrichment;
    private readonly bool _enableComputeDiscovery;

    public AzureCloudAdapter(
        CanopyConfig cfg,
        HttpClient? httpClient = null,
        IArmTokenProvider? tokenProvider = null,
        string? armBaseUrl = null,
        bool? enableDefenderEnrichment = null,
        bool? enableComputeDiscovery = null)
    {
        _subscriptions = cfg.Subscriptions;
        _armBaseUrl = (armBaseUrl ?? DefaultArmBaseUrl).TrimEnd('/');
        _tokenProvider = tokenProvider ?? new ManagedIdentityTokenProvider(cfg.ManagedIdentityClientId, _armBaseUrl);
        _http = httpClient ?? CreateDefaultHttpClient();
        _enableDefenderEnrichment = enableDefenderEnrichment
            ?? string.Equals(cfg.Mode, "azure", StringComparison.OrdinalIgnoreCase);
        _enableComputeDiscovery = enableComputeDiscovery
            ?? string.Equals(cfg.Mode, "azure", StringComparison.OrdinalIgnoreCase);
    }

    private bool Buffers => _enableDefenderEnrichment || _enableComputeDiscovery;

    public static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(35)
        };
    }

    public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var resources = new List<CloudResource>();
        var options = new Dictionary<string, object>
        {
            ["resultFormat"] = "objectArray",
            ["$top"] = 1000
        };
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var url = $"{_armBaseUrl}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}";

        while (true)
        {
            var payload = new Dictionary<string, object>
            {
                ["subscriptions"] = _subscriptions,
                ["query"] = ResourceGraphQuery,
                ["options"] = options
            };

            using var doc = await CallAsync(HttpMethod.Post, url, payload, ct);

            if (!doc.RootElement.TryGetProperty("data", out var dataElem) || dataElem.ValueKind != JsonValueKind.Array)
            {
                throw new UpstreamAzureException("Azure Resource Graph response missing data array");
            }

            foreach (var item in dataElem.EnumerateArray())
            {
                var resource = item.Deserialize<CloudResource>();
                if (resource is not null)
                {
                    resource.PostureProvenance = [PostureDetails.SourceResourceGraph];
                    if (Buffers)
                    {
                        resources.Add(resource);
                    }
                    else
                    {
                        yield return resource;
                    }
                }
            }

            string? skipToken = null;
            if (doc.RootElement.TryGetProperty("$skipToken", out var tokenElem) && tokenElem.ValueKind == JsonValueKind.String)
            {
                skipToken = tokenElem.GetString();
            }

            if (string.IsNullOrEmpty(skipToken))
            {
                if (doc.RootElement.TryGetProperty("resultTruncated", out var truncatedElem))
                {
                    var isTruncated = truncatedElem.ValueKind == JsonValueKind.True
                        || (truncatedElem.ValueKind == JsonValueKind.String
                            && string.Equals(truncatedElem.GetString(), "true", StringComparison.OrdinalIgnoreCase));
                    if (isTruncated)
                    {
                        throw new UpstreamAzureException("Azure returned an incomplete snapshot");
                    }
                }
                break;
            }

            if (!seenTokens.Add(skipToken))
            {
                throw new UpstreamAzureException("Azure repeated a pagination token");
            }

            options = new Dictionary<string, object>(options)
            {
                ["$skipToken"] = skipToken
            };
        }

        if (!Buffers)
        {
            yield break;
        }

        Dictionary<string, int>? defenderCounts = null;
        Dictionary<string, ComputeProfile>? compute = null;
        if (resources.Count > 0)
        {
            if (_enableDefenderEnrichment)
            {
                defenderCounts = await TryFetchDefenderRecommendationsAsync(url, ct);
            }

            if (_enableComputeDiscovery)
            {
                compute = await TryDiscoverComputeAsync(url, ct);
            }
        }

        foreach (var resource in resources)
        {
            if (compute is not null
                && compute.TryGetValue((resource.Id ?? string.Empty).ToLowerInvariant(), out var profile))
            {
                resource.Compute = profile;
            }
            else if (_enableComputeDiscovery && compute is null)
            {
                resource.ComputeUnavailable = true;
            }

            if (!_enableDefenderEnrichment)
            {
                yield return resource;
                continue;
            }

            if (defenderCounts is { Count: > 0 })
            {
                var key = (resource.Id ?? string.Empty).ToLowerInvariant();
                resource.DefenderRecommendations = defenderCounts.TryGetValue(key, out var count) ? count : 0;
                resource.PostureProvenance = [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud];
            }
            else
            {
                resource.DefenderRecommendations = null;
                resource.PostureProvenance = [PostureDetails.SourceResourceGraph];
            }

            yield return resource;
        }
    }

    /// <summary>
    /// Runs the read-only compute catalogue queries. Returns null (no compute data) if any query fails,
    /// so a partially visible estate is never reported as a complete runtime inventory.
    /// </summary>
    private async Task<Dictionary<string, ComputeProfile>?> TryDiscoverComputeAsync(string url, CancellationToken ct)
    {
        try
        {
            var rows = new List<List<JsonElement>>();
            foreach (var query in ComputeDiscovery.AllQueries)
            {
                rows.Add(await QueryAllAsync(url, query, ct));
            }

            return ComputeDiscovery.Build(rows[0], rows[1], rows[2], rows[3], rows[4], rows[5], rows[6]);
        }
        catch (Exception ex) when (ex is UpstreamAzureException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<List<JsonElement>> QueryAllAsync(string url, string query, CancellationToken ct)
    {
        var results = new List<JsonElement>();
        var options = new Dictionary<string, object>
        {
            ["resultFormat"] = "objectArray",
            ["$top"] = 1000
        };
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            var payload = new Dictionary<string, object>
            {
                ["subscriptions"] = _subscriptions,
                ["query"] = query,
                ["options"] = options
            };

            using var doc = await CallAsync(HttpMethod.Post, url, payload, ct);
            if (!doc.RootElement.TryGetProperty("data", out var dataElem) || dataElem.ValueKind != JsonValueKind.Array)
            {
                throw new UpstreamAzureException("Azure Resource Graph response missing data array");
            }

            results.AddRange(dataElem.EnumerateArray().Select(e => e.Clone()));

            string? skipToken = null;
            if (doc.RootElement.TryGetProperty("$skipToken", out var tokenElem) && tokenElem.ValueKind == JsonValueKind.String)
            {
                skipToken = tokenElem.GetString();
            }

            if (string.IsNullOrEmpty(skipToken))
            {
                return results;
            }

            if (!seenTokens.Add(skipToken))
            {
                throw new UpstreamAzureException("Azure repeated a pagination token");
            }

            options = new Dictionary<string, object>(options) { ["$skipToken"] = skipToken };
        }
    }

    private async Task<Dictionary<string, int>?> TryFetchDefenderRecommendationsAsync(string url, CancellationToken ct)
    {
        try
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var options = new Dictionary<string, object>
            {
                ["resultFormat"] = "objectArray",
                ["$top"] = 1000
            };
            var seenTokens = new HashSet<string>(StringComparer.Ordinal);

            while (true)
            {
                var payload = new Dictionary<string, object>
                {
                    ["subscriptions"] = _subscriptions,
                    ["query"] = DefenderAssessmentsQuery,
                    ["options"] = options
                };

                using var doc = await CallAsync(HttpMethod.Post, url, payload, ct);
                if (!doc.RootElement.TryGetProperty("data", out var dataElem) || dataElem.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                foreach (var item in dataElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? resourceId = null;
                    if (item.TryGetProperty("resourceId", out var ridElem) && ridElem.ValueKind == JsonValueKind.String)
                    {
                        resourceId = ridElem.GetString();
                    }
                    else if (item.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String)
                    {
                        resourceId = idElem.GetString();
                    }

                    if (string.IsNullOrWhiteSpace(resourceId))
                    {
                        continue;
                    }

                    var count = 0;
                    if (item.TryGetProperty("recommendationCount", out var countElem) && countElem.TryGetInt32(out var parsed))
                    {
                        count = parsed;
                    }
                    else if (item.TryGetProperty("count_", out var fallbackCount) && fallbackCount.TryGetInt32(out var parsedFallback))
                    {
                        count = parsedFallback;
                    }

                    if (count >= 0)
                    {
                        var normalizedId = resourceId.Trim().ToLowerInvariant();
                        counts[normalizedId] = counts.TryGetValue(normalizedId, out var existing)
                            ? existing + count
                            : count;
                    }
                }

                string? skipToken = null;
                if (doc.RootElement.TryGetProperty("$skipToken", out var tokenElem) && tokenElem.ValueKind == JsonValueKind.String)
                {
                    skipToken = tokenElem.GetString();
                }

                if (string.IsNullOrEmpty(skipToken))
                {
                    break;
                }

                if (!seenTokens.Add(skipToken))
                {
                    return null;
                }

                options = new Dictionary<string, object>(options)
                {
                    ["$skipToken"] = skipToken
                };
            }

            return counts.Count > 0 ? counts : null;
        }
        catch (Exception ex) when (ex is UpstreamAzureException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public string BuildTagsUrl(string resourceId)
    {
        ResourceIdValidator.CheckedId(resourceId, _subscriptions);
        var escaped = string.Join("/", resourceId.Split('/').Select(Uri.EscapeDataString));
        return $"{_armBaseUrl}{escaped}/providers/Microsoft.Resources/tags/default?api-version={TagApiVersion}";
    }

    public async Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default)
    {
        using var doc = await CallAsync(HttpMethod.Get, BuildTagsUrl(resourceId), null, ct);
        if (doc.RootElement.TryGetProperty("properties", out var props)
            && props.TryGetProperty("tags", out var tagsElem)
            && tagsElem.ValueKind == JsonValueKind.Object)
        {
            return tagsElem.Deserialize<Dictionary<string, string>>() ?? new Dictionary<string, string>();
        }
        return new Dictionary<string, string>();
    }

    public async Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>
        {
            ["operation"] = "Merge",
            ["properties"] = new Dictionary<string, object>
            {
                ["tags"] = changes
            }
        };

        using var _ = await CallAsync(HttpMethod.Patch, BuildTagsUrl(resourceId), body, ct);
    }

    private async Task<JsonDocument> CallAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        var token = await _tokenProvider.GetTokenAsync(ct);
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage res;
        try
        {
            res = await _http.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new UpstreamAzureException("ARM request failed", ex);
        }

        using (res)
        {
            var status = (int)res.StatusCode;
            if (status < 200 || status >= 300)
            {
                throw new UpstreamAzureException($"ARM returned HTTP {status}");
            }

            var content = await res.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(content))
            {
                return JsonDocument.Parse("{}");
            }
            return JsonDocument.Parse(content);
        }
    }
}

public static class CloudAdapterFactory
{
    public static ICloudAdapter Create(LedgerDatabase database, CanopyConfig cfg) =>
        cfg.Mode == "demo"
            ? new DemoCloudAdapter(database, cfg)
            : new AzureCloudAdapter(cfg);
}
