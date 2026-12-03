using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Canopy.Core.Config;

namespace Canopy.Core.Auth;

public sealed class ManagedIdentityGraphTokenProvider : IGraphTokenProvider
{
    public const string DefaultGraphScope = "https://graph.microsoft.com/.default";
    private readonly TokenCredential _credential;
    private readonly string _scope;

    public ManagedIdentityGraphTokenProvider(string? managedIdentityClientId, string scope = DefaultGraphScope)
    {
        _credential = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new ManagedIdentityCredential() : new ManagedIdentityCredential(managedIdentityClientId);
        _scope = scope;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default) =>
        (await _credential.GetTokenAsync(new TokenRequestContext([_scope]), ct)).Token;
}

public sealed class MicrosoftGraphGroupResolver : IGraphGroupResolver
{
    public const string DefaultGraphBaseUrl = "https://graph.microsoft.com";
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);
    private const int MaxGroupIdsPerRequest = 20;
    private static readonly IReadOnlySet<string> EmptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private readonly IGraphTokenProvider _tokenProvider;
    private readonly HttpClient _http;
    private readonly TimeSpan _cacheTtl;
    private readonly TimeProvider _time;
    private readonly Action<string>? _onWarning;
    private readonly string _graphBaseUrl;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public MicrosoftGraphGroupResolver(
        CanopyConfig cfg, HttpClient? httpClient = null, IGraphTokenProvider? tokenProvider = null,
        TimeSpan? cacheTtl = null, TimeProvider? timeProvider = null, Action<string>? onWarning = null, string? graphBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        _graphBaseUrl = (graphBaseUrl ?? DefaultGraphBaseUrl).TrimEnd('/');
        _tokenProvider = tokenProvider ?? new ManagedIdentityGraphTokenProvider(cfg.ManagedIdentityClientId, _graphBaseUrl + "/.default");
        _http = httpClient ?? CreateDefaultHttpClient();
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _time = timeProvider ?? TimeProvider.System;
        _onWarning = onWarning;
    }

    public static HttpClient CreateDefaultHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<IReadOnlySet<string>> CheckMemberGroupsAsync(string userObjectId, IReadOnlyCollection<string> groupIds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userObjectId) || groupIds is null || groupIds.Count == 0) return EmptySet;

        var uid = userObjectId.Trim();
        var sorted = groupIds.Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).OrderBy(g => g, StringComparer.Ordinal).ToArray();
        if (sorted.Length == 0) return EmptySet;

        var key = $"{uid.ToLowerInvariant()}|{string.Join(",", sorted)}";
        if (_cacheTtl > TimeSpan.Zero && _cache.TryGetValue(key, out var cached) && _time.GetUtcNow() < cached.ExpiresAt)
            return cached.MatchedGroupIds;

        try
        {
            var token = await _tokenProvider.GetTokenAsync(ct);
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var url = $"{_graphBaseUrl}/v1.0/users/{Uri.EscapeDataString(uid)}/checkMemberGroups";

            foreach (var chunk in sorted.Chunk(MaxGroupIdsPerRequest))
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { groupIds = chunk }), Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var res = await _http.SendAsync(req, ct);
                if ((int)res.StatusCode is < 200 or >= 300)
                {
                    _onWarning?.Invoke($"Microsoft Graph checkMemberGroups failed with HTTP {(int)res.StatusCode}");
                    return EmptySet;
                }

                var content = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(content) ? "{}" : content);
                if (!doc.RootElement.TryGetProperty("value", out var vals) || vals.ValueKind != JsonValueKind.Array)
                {
                    _onWarning?.Invoke("Microsoft Graph checkMemberGroups returned unexpected payload");
                    return EmptySet;
                }

                foreach (var item in vals.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        matched.Add(item.GetString()!.Trim());
            }

            if (_cacheTtl > TimeSpan.Zero) _cache[key] = new CacheEntry(matched, _time.GetUtcNow().Add(_cacheTtl));
            return matched;
        }
        catch (Exception ex)
        {
            _onWarning?.Invoke($"Microsoft Graph checkMemberGroups failed: {ex.GetType().Name}");
            return EmptySet;
        }
    }

    private sealed record CacheEntry(IReadOnlySet<string> MatchedGroupIds, DateTimeOffset ExpiresAt);
}
