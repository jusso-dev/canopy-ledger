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
        "publicNetworkAccess=tostring(properties.publicNetworkAccess) | order by id asc";

    private readonly IReadOnlyList<string> _subscriptions;
    private readonly IArmTokenProvider _tokenProvider;
    private readonly HttpClient _http;
    private readonly string _armBaseUrl;

    public AzureCloudAdapter(CanopyConfig cfg, HttpClient? httpClient = null, IArmTokenProvider? tokenProvider = null, string? armBaseUrl = null)
    {
        _subscriptions = cfg.Subscriptions;
        _armBaseUrl = (armBaseUrl ?? DefaultArmBaseUrl).TrimEnd('/');
        _tokenProvider = tokenProvider ?? new ManagedIdentityTokenProvider(cfg.ManagedIdentityClientId, _armBaseUrl);
        _http = httpClient ?? CreateDefaultHttpClient();
    }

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
                ["query"] = ResourceGraphQuery,
                ["options"] = options
            };

            var url = $"{_armBaseUrl}/providers/Microsoft.ResourceGraph/resources?api-version={ResourceGraphApiVersion}";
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
                    yield return resource;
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
