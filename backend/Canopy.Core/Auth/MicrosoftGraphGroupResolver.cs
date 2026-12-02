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

    public ManagedIdentityGraphTokenProvider(
        string? managedIdentityClientId,
        string scope = DefaultGraphScope)
    {
        _credential = string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new ManagedIdentityCredential()
            : new ManagedIdentityCredential(managedIdentityClientId);
        _scope = scope;
    }

    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        var token = await _credential.GetTokenAsync(new TokenRequestContext([_scope]), ct);
        return token.Token;
    }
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
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _onWarning;
    private readonly string _graphBaseUrl;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public MicrosoftGraphGroupResolver(
        CanopyConfig cfg,
        HttpClient? httpClient = null,
        IGraphTokenProvider? tokenProvider = null,
        TimeSpan? cacheTtl = null,
        TimeProvider? timeProvider = null,
        Action<string>? onWarning = null,
        string? graphBaseUrl = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        _graphBaseUrl = (graphBaseUrl ?? DefaultGraphBaseUrl).TrimEnd('/');
        _tokenProvider = tokenProvider ?? new ManagedIdentityGraphTokenProvider(
            cfg.ManagedIdentityClientId,
            _graphBaseUrl + "/.default");
        _http = httpClient ?? CreateDefaultHttpClient();
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _onWarning = onWarning;
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<IReadOnlySet<string>> CheckMemberGroupsAsync(
        string userObjectId,
        IReadOnlyCollection<string> groupIds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userObjectId) || groupIds is null || groupIds.Count == 0)
        {
            return EmptySet;
        }

        var normalizedUserId = userObjectId.Trim();
        var sortedGroupIds = groupIds
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(g => g, StringComparer.Ordinal)
            .ToArray();

        if (sortedGroupIds.Length == 0)
        {
            return EmptySet;
        }

        var cacheKey = $"{normalizedUserId.ToLowerInvariant()}|{string.Join(",", sortedGroupIds)}";
        var now = _timeProvider.GetUtcNow();

        if (_cacheTtl > TimeSpan.Zero
            && _cache.TryGetValue(cacheKey, out var cached)
            && now < cached.ExpiresAt)
        {
            return cached.MatchedGroupIds;
        }

        try
        {
            var token = await _tokenProvider.GetTokenAsync(ct);
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var url = $"{_graphBaseUrl}/v1.0/users/{Uri.EscapeDataString(normalizedUserId)}/checkMemberGroups";

            foreach (var chunk in sortedGroupIds.Chunk(MaxGroupIdsPerRequest))
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(
                    JsonSerializer.Serialize(new { groupIds = chunk }),
                    Encoding.UTF8,
                    "application/json");

                using var res = await _http.SendAsync(req, ct);
                var status = (int)res.StatusCode;
                if (status < 200 || status >= 300)
                {
                    _onWarning?.Invoke($"Microsoft Graph checkMemberGroups failed with HTTP {status}");
                    return EmptySet;
                }

                var content = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(content) ? "{}" : content);
                if (!doc.RootElement.TryGetProperty("value", out var valueElem)
                    || valueElem.ValueKind != JsonValueKind.Array)
                {
                    _onWarning?.Invoke("Microsoft Graph checkMemberGroups returned unexpected payload");
                    return EmptySet;
                }

                foreach (var item in valueElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var groupId = item.GetString();
                        if (!string.IsNullOrWhiteSpace(groupId))
                        {
                            matched.Add(groupId.Trim());
                        }
                    }
                }
            }

            if (_cacheTtl > TimeSpan.Zero)
            {
                var expiresAt = _timeProvider.GetUtcNow().Add(_cacheTtl);
                _cache[cacheKey] = new CacheEntry(matched, expiresAt);
            }

            return matched;
        }
        catch (Exception ex)
        {
            // Never log exception messages, tokens, or request headers.
            _onWarning?.Invoke($"Microsoft Graph checkMemberGroups failed: {ex.GetType().Name}");
            return EmptySet;
        }
    }

    private sealed record CacheEntry(IReadOnlySet<string> MatchedGroupIds, DateTimeOffset ExpiresAt);
}
