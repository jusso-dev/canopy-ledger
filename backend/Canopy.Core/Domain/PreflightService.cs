using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.ThreatIntel;

namespace Canopy.Core.Domain;

public sealed class PreflightCheck
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
    [JsonPropertyName("details")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public object? Details { get; set; }
}

public sealed class PreflightReport
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("mode")] public string Mode { get; set; } = string.Empty;
    [JsonPropertyName("checkedAt")] public string CheckedAt { get; set; } = string.Empty;
    [JsonPropertyName("checks")] public List<PreflightCheck> Checks { get; set; } = new();
}

public sealed class PreflightService(
    CanopyConfig cfg, ILedgerRepository repository, IArmTokenProvider? armTokenProvider = null,
    HttpClient? httpClient = null, string? armBaseUrl = null, Func<string, string?>? getEnvironmentVariable = null,
    TimeProvider? timeProvider = null, ThreatIntelService? threatIntel = null)
{
    public const string ResourceGraphCountQuery = "Resources | count";

    private readonly CanopyConfig _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    private readonly ILedgerRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly string _armBaseUrl = (armBaseUrl ?? AzureCloudAdapter.DefaultArmBaseUrl).TrimEnd('/');
    private readonly HttpClient _http = httpClient ?? CreateDefaultHttpClient();
    private readonly Func<string, string?> _getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public static HttpClient CreateDefaultHttpClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

    private static PreflightCheck Check(string name, string status, string message, object? details = null) =>
        new() { Name = name, Status = status, Message = message, Details = details };

    public async Task<PreflightReport> RunAsync(CancellationToken ct = default)
    {
        var checks = new List<PreflightCheck>
        {
            CheckConfig(), await CheckDatabaseAsync(ct), CheckTeamsWorkflows(),
            await CheckSubscriptionsAsync(ct), CheckEntraGroups()
        };
        if (threatIntel is not null) checks.Add(CheckThreatIntel(threatIntel));

        return new PreflightReport
        {
            Status = checks.Any(c => c.Status == "error") ? "error" : checks.Any(c => c.Status == "warning") ? "warning" : "ok",
            Mode = _cfg.Mode, CheckedAt = _time.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss+00:00"), Checks = checks
        };
    }

    private PreflightCheck CheckThreatIntel(ThreatIntelService intel)
    {
        var ageDays = DateTimeOffset.TryParse(intel.Lifecycle.AsOf, out var p) ? (int)(_time.GetUtcNow() - p).TotalDays : (int?)null;
        var stale = ageDays is null or > 120;
        var feed = intel.FeedName;
        return Check("threat_intel", feed is null || stale ? "warning" : "ok",
            feed is null ? "CVE lookups disabled (CANOPY_CVE_FEED=off); runtime lifecycle only"
                : stale ? $"Lifecycle snapshot is {ageDays} days old; run scripts/refresh-lifecycle.py and redeploy"
                : $"CVE feed: {feed}; lifecycle snapshot {intel.Lifecycle.AsOf}",
            new { vulnerabilityFeed = feed, lifecycleSource = intel.Lifecycle.Source, lifecycleSnapshot = intel.Lifecycle.AsOf, lifecycleAgeDays = ageDays });
    }

    private PreflightCheck CheckConfig()
    {
        try
        {
            SettingsLoader.Validate(_cfg);
            return Check("config", "ok", "Configuration is valid",
                new { teams = _cfg.Teams.Count, subscriptions = _cfg.Subscriptions.Count, reviewDays = _cfg.ReviewDays, tagKeys = _cfg.TagKeys.AsDictionary() });
        }
        catch (ArgumentException ex) { return Check("config", "error", ex.Message); }
    }

    private async Task<PreflightCheck> CheckDatabaseAsync(CancellationToken ct)
    {
        var provider = _repository.ProviderName;
        try
        {
            var ok = await _repository.CheckHealthAsync(ct);
            return Check("database", ok ? "ok" : "error",
                ok ? $"Database ({provider}) is reachable" : $"Database ({provider}) health check failed", new { provider });
        }
        catch (Exception ex) { return Check("database", "error", $"Database ({provider}) health check failed: {ex.GetType().Name}", new { provider }); }
    }

    private PreflightCheck CheckTeamsWorkflows()
    {
        var list = new List<object>();
        int missing = 0, invalid = 0;
        foreach (var (key, team) in _cfg.Teams.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var env = team.WorkflowEnv ?? string.Empty;
            var raw = string.IsNullOrWhiteSpace(env) ? null : _getEnv(env);
            var status = string.IsNullOrWhiteSpace(raw) ? (++missing > 0 ? "missing" : "missing")
                : !Uri.TryCreate(raw, UriKind.Absolute, out var u) || !string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(u.Host)
                    ? (++invalid > 0 ? "invalid-scheme" : "invalid-scheme") : "pass";
            list.Add(new { team = key, workflowEnv = env, status });
        }
        var (st, msg) = invalid > 0
            ? ("error", $"{invalid} team workflow URL(s) do not use HTTPS{(missing > 0 ? $" and {missing} are not configured" : string.Empty)}")
            : missing > 0 ? ("warning", $"{missing} of {_cfg.Teams.Count} team workflow environment variable(s) are not set")
            : ("ok", $"All {_cfg.Teams.Count} team workflow URL(s) are configured with HTTPS");
        return Check("teams_workflows", st, msg, new { teams = list });
    }

    private async Task<PreflightCheck> CheckSubscriptionsAsync(CancellationToken ct)
    {
        if (!string.Equals(_cfg.Mode, "azure", StringComparison.Ordinal))
            return Check("subscriptions", "ok", "Demo mode uses synthetic inventory",
                new { subscriptions = _cfg.Subscriptions.Select(s => new { subscriptionId = s, status = "demo", accessible = true }).ToList() });

        string token;
        try { token = await (armTokenProvider ?? new ManagedIdentityTokenProvider(_cfg.ManagedIdentityClientId, _armBaseUrl)).GetTokenAsync(ct); }
        catch (Exception ex)
        {
            return Check("subscriptions", "error", $"Unable to acquire Azure Resource Manager token: {ex.GetType().Name}",
                new { inaccessibleSubscriptions = _cfg.Subscriptions.ToList() });
        }

        var url = $"{_armBaseUrl}/providers/Microsoft.ResourceGraph/resources?api-version={AzureCloudAdapter.ResourceGraphApiVersion}";
        var checks = await Task.WhenAll(_cfg.Subscriptions.Select(sub => CheckSubAsync(url, token, sub, ct)));
        var inaccessible = checks.Where(c => !c.Ok).Select(c => c.Sub).ToList();
        return Check("subscriptions", inaccessible.Count > 0 ? "error" : "ok",
            inaccessible.Count > 0
                ? $"Inaccessible subscription(s) for Resource Graph Reader check: {string.Join(", ", inaccessible)}"
                : $"All {_cfg.Subscriptions.Count} configured subscription(s) are accessible via Azure Resource Graph",
            new { subscriptions = checks.Select(c => c.Detail).ToList(), inaccessibleSubscriptions = inaccessible });
    }

    private async Task<(string Sub, bool Ok, object Detail)> CheckSubAsync(string url, string token, string sub, CancellationToken ct)
    {
        var payload = new { subscriptions = new[] { sub }, query = ResourceGraphCountQuery, options = new { resultFormat = "objectArray" } };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await _http.SendAsync(req, ct);
            var code = (int)res.StatusCode;
            return code is >= 200 and < 300
                ? (sub, true, (object)new { subscriptionId = sub, accessible = true, status = "ok", httpStatus = code, resourceCount = TryReadCount(await res.Content.ReadAsStringAsync(ct)) })
                : (sub, false, new { subscriptionId = sub, accessible = false, status = "error", httpStatus = code, reason = $"HTTP {code}" });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        { return (sub, false, new { subscriptionId = sub, accessible = false, status = "error", reason = ex.GetType().Name }); }
    }

    private PreflightCheck CheckEntraGroups()
    {
        var withGroup = _cfg.Teams.Values.Count(t => !string.IsNullOrWhiteSpace(t.EntraGroupId));
        var withMembers = _cfg.Teams.Values.Count(t => t.Members.Count > 0);
        var explicitMembers = _cfg.Teams.Values.Sum(t => t.Members.Count);
        var opGroup = !string.IsNullOrWhiteSpace(_cfg.OperatorGroupId);
        var explicitOps = _cfg.Operators.Count;
        return Check("entra_groups", "ok",
            $"Teams using entra_group_id: {withGroup}/{_cfg.Teams.Count} (explicit member lists: {withMembers}/{_cfg.Teams.Count}, total explicit members: {explicitMembers}); operator_group_id configured: {(opGroup ? "yes" : "no")} (explicit operators: {explicitOps})",
            new { totalTeams = _cfg.Teams.Count, teamsWithEntraGroup = withGroup, teamsWithExplicitMembers = withMembers, explicitMemberCount = explicitMembers, operatorGroupConfigured = opGroup, explicitOperatorCount = explicitOps });
    }

    private static long? TryReadCount(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && (item.TryGetProperty("Count", out var p) || item.TryGetProperty("count_", out p)) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var n))
                        return n;
        }
        catch (JsonException) { }
        return null;
    }
}
