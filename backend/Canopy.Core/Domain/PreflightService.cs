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
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Details { get; set; }
}

public sealed class PreflightReport
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "ok";

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = string.Empty;

    [JsonPropertyName("checkedAt")]
    public string CheckedAt { get; set; } = string.Empty;

    [JsonPropertyName("checks")]
    public List<PreflightCheck> Checks { get; set; } = new();
}

public sealed class PreflightService
{
    public const string ResourceGraphCountQuery = "Resources | count";

    private readonly CanopyConfig _cfg;
    private readonly ILedgerRepository _repository;
    private readonly IArmTokenProvider? _armTokenProvider;
    private readonly HttpClient _http;
    private readonly string _armBaseUrl;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly TimeProvider _timeProvider;
    private readonly ThreatIntelService? _threatIntel;

    public PreflightService(
        CanopyConfig cfg,
        ILedgerRepository repository,
        IArmTokenProvider? armTokenProvider = null,
        HttpClient? httpClient = null,
        string? armBaseUrl = null,
        Func<string, string?>? getEnvironmentVariable = null,
        TimeProvider? timeProvider = null,
        ThreatIntelService? threatIntel = null)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _armBaseUrl = (armBaseUrl ?? AzureCloudAdapter.DefaultArmBaseUrl).TrimEnd('/');
        _armTokenProvider = armTokenProvider;
        _http = httpClient ?? CreateDefaultHttpClient();
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _threatIntel = threatIntel;
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public async Task<PreflightReport> RunAsync(CancellationToken ct = default)
    {
        var checks = new List<PreflightCheck>
        {
            CheckConfig(),
            await CheckDatabaseAsync(ct),
            CheckTeamsWorkflows(),
            await CheckSubscriptionsAsync(ct),
            CheckEntraGroups()
        };

        if (_threatIntel is not null)
        {
            checks.Add(CheckThreatIntel(_threatIntel));
        }

        var overallStatus = "ok";
        if (checks.Any(c => string.Equals(c.Status, "error", StringComparison.Ordinal)))
        {
            overallStatus = "error";
        }
        else if (checks.Any(c => string.Equals(c.Status, "warning", StringComparison.Ordinal)))
        {
            overallStatus = "warning";
        }

        return new PreflightReport
        {
            Status = overallStatus,
            Mode = _cfg.Mode,
            CheckedAt = _timeProvider.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss+00:00"),
            Checks = checks
        };
    }

    private PreflightCheck CheckThreatIntel(ThreatIntelService intel)
    {
        var asOf = DateTimeOffset.TryParse(intel.Lifecycle.AsOf, out var parsed) ? parsed : (DateTimeOffset?)null;
        var ageDays = asOf is null ? (int?)null : (int)(_timeProvider.GetUtcNow() - asOf.Value).TotalDays;
        var stale = ageDays is null or > 120;
        var feed = intel.FeedName;

        return new PreflightCheck
        {
            Name = "threat_intel",
            Status = feed is null || stale ? "warning" : "ok",
            Message = feed is null
                ? "CVE lookups disabled (CANOPY_CVE_FEED=off); runtime lifecycle only"
                : stale
                    ? $"Lifecycle snapshot is {ageDays} days old; run scripts/refresh-lifecycle.py and redeploy"
                    : $"CVE feed: {feed}; lifecycle snapshot {intel.Lifecycle.AsOf}",
            Details = new
            {
                vulnerabilityFeed = feed,
                lifecycleSource = intel.Lifecycle.Source,
                lifecycleSnapshot = intel.Lifecycle.AsOf,
                lifecycleAgeDays = ageDays
            }
        };
    }

    private PreflightCheck CheckConfig()
    {
        try
        {
            SettingsLoader.Validate(_cfg);
            return new PreflightCheck
            {
                Name = "config",
                Status = "ok",
                Message = "Configuration is valid",
                Details = new
                {
                    teams = _cfg.Teams.Count,
                    subscriptions = _cfg.Subscriptions.Count,
                    reviewDays = _cfg.ReviewDays,
                    tagKeys = _cfg.TagKeys.AsDictionary()
                }
            };
        }
        catch (ArgumentException ex)
        {
            return new PreflightCheck
            {
                Name = "config",
                Status = "error",
                Message = ex.Message
            };
        }
    }

    private async Task<PreflightCheck> CheckDatabaseAsync(CancellationToken ct)
    {
        var provider = _repository.ProviderName;
        try
        {
            var healthy = await _repository.CheckHealthAsync(ct);
            return new PreflightCheck
            {
                Name = "database",
                Status = healthy ? "ok" : "error",
                Message = healthy
                    ? $"Database ({provider}) is reachable"
                    : $"Database ({provider}) health check failed",
                Details = new
                {
                    provider
                }
            };
        }
        catch (Exception ex)
        {
            return new PreflightCheck
            {
                Name = "database",
                Status = "error",
                Message = $"Database ({provider}) health check failed: {ex.GetType().Name}",
                Details = new
                {
                    provider
                }
            };
        }
    }

    private PreflightCheck CheckTeamsWorkflows()
    {
        var teamStatuses = new List<object>();
        var missingCount = 0;
        var invalidSchemeCount = 0;

        foreach (var (teamKey, team) in _cfg.Teams.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            var envName = team.WorkflowEnv ?? string.Empty;
            string status;

            if (string.IsNullOrWhiteSpace(envName))
            {
                status = "missing";
                missingCount++;
            }
            else
            {
                var rawValue = _getEnvironmentVariable(envName);
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    status = "missing";
                    missingCount++;
                }
                else if (!Uri.TryCreate(rawValue, UriKind.Absolute, out var uri)
                    || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(uri.Host))
                {
                    status = "invalid-scheme";
                    invalidSchemeCount++;
                }
                else
                {
                    status = "pass";
                }
            }

            teamStatuses.Add(new
            {
                team = teamKey,
                workflowEnv = envName,
                status
            });
        }

        string checkStatus;
        string message;
        if (invalidSchemeCount > 0)
        {
            checkStatus = "error";
            message = $"{invalidSchemeCount} team workflow URL(s) do not use HTTPS" +
                (missingCount > 0 ? $" and {missingCount} are not configured" : string.Empty);
        }
        else if (missingCount > 0)
        {
            checkStatus = "warning";
            message = $"{missingCount} of {_cfg.Teams.Count} team workflow environment variable(s) are not set";
        }
        else
        {
            checkStatus = "ok";
            message = $"All {_cfg.Teams.Count} team workflow URL(s) are configured with HTTPS";
        }

        return new PreflightCheck
        {
            Name = "teams_workflows",
            Status = checkStatus,
            Message = message,
            Details = new
            {
                teams = teamStatuses
            }
        };
    }

    private async Task<PreflightCheck> CheckSubscriptionsAsync(CancellationToken ct)
    {
        if (!string.Equals(_cfg.Mode, "azure", StringComparison.Ordinal))
        {
            return new PreflightCheck
            {
                Name = "subscriptions",
                Status = "ok",
                Message = "Demo mode uses synthetic inventory",
                Details = new
                {
                    subscriptions = _cfg.Subscriptions
                        .Select(s => new { subscriptionId = s, status = "demo", accessible = true })
                        .ToList()
                }
            };
        }

        var tokenProvider = _armTokenProvider
            ?? new ManagedIdentityTokenProvider(_cfg.ManagedIdentityClientId, _armBaseUrl);

        string token;
        try
        {
            token = await tokenProvider.GetTokenAsync(ct);
        }
        catch (Exception ex)
        {
            return new PreflightCheck
            {
                Name = "subscriptions",
                Status = "error",
                Message = $"Unable to acquire Azure Resource Manager token: {ex.GetType().Name}",
                Details = new
                {
                    inaccessibleSubscriptions = _cfg.Subscriptions.ToList()
                }
            };
        }

        var url = $"{_armBaseUrl}/providers/Microsoft.ResourceGraph/resources?api-version={AzureCloudAdapter.ResourceGraphApiVersion}";
        var results = new List<object>();
        var inaccessible = new List<string>();

        foreach (var subscriptionId in _cfg.Subscriptions)
        {
            var payload = new Dictionary<string, object>
            {
                ["subscriptions"] = new[] { subscriptionId },
                ["query"] = ResourceGraphCountQuery,
                ["options"] = new Dictionary<string, object>
                {
                    ["resultFormat"] = "objectArray"
                }
            };

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var res = await _http.SendAsync(req, ct);
                var statusCode = (int)res.StatusCode;
                if (statusCode is >= 200 and < 300)
                {
                    long? resourceCount = null;
                    var body = await res.Content.ReadAsStringAsync(ct);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        resourceCount = TryReadResourceCount(body);
                    }

                    results.Add(new
                    {
                        subscriptionId,
                        accessible = true,
                        status = "ok",
                        httpStatus = statusCode,
                        resourceCount
                    });
                }
                else
                {
                    inaccessible.Add(subscriptionId);
                    results.Add(new
                    {
                        subscriptionId,
                        accessible = false,
                        status = "error",
                        httpStatus = statusCode,
                        reason = $"HTTP {statusCode}"
                    });
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                inaccessible.Add(subscriptionId);
                results.Add(new
                {
                    subscriptionId,
                    accessible = false,
                    status = "error",
                    reason = ex.GetType().Name
                });
            }
        }

        if (inaccessible.Count > 0)
        {
            return new PreflightCheck
            {
                Name = "subscriptions",
                Status = "error",
                Message = $"Inaccessible subscription(s) for Resource Graph Reader check: {string.Join(", ", inaccessible)}",
                Details = new
                {
                    subscriptions = results,
                    inaccessibleSubscriptions = inaccessible
                }
            };
        }

        return new PreflightCheck
        {
            Name = "subscriptions",
            Status = "ok",
            Message = $"All {_cfg.Subscriptions.Count} configured subscription(s) are accessible via Azure Resource Graph",
            Details = new
            {
                subscriptions = results,
                inaccessibleSubscriptions = inaccessible
            }
        };
    }

    private PreflightCheck CheckEntraGroups()
    {
        var teamsWithEntraGroup = _cfg.Teams.Values.Count(t => !string.IsNullOrWhiteSpace(t.EntraGroupId));
        var teamsWithExplicitMembers = _cfg.Teams.Values.Count(t => t.Members.Count > 0);
        var explicitMemberCount = _cfg.Teams.Values.Sum(t => t.Members.Count);
        var operatorGroupConfigured = !string.IsNullOrWhiteSpace(_cfg.OperatorGroupId);
        var explicitOperatorCount = _cfg.Operators.Count;

        var message =
            $"Teams using entra_group_id: {teamsWithEntraGroup}/{_cfg.Teams.Count} " +
            $"(explicit member lists: {teamsWithExplicitMembers}/{_cfg.Teams.Count}, total explicit members: {explicitMemberCount}); " +
            $"operator_group_id configured: {(operatorGroupConfigured ? "yes" : "no")} " +
            $"(explicit operators: {explicitOperatorCount})";

        return new PreflightCheck
        {
            Name = "entra_groups",
            Status = "ok",
            Message = message,
            Details = new
            {
                totalTeams = _cfg.Teams.Count,
                teamsWithEntraGroup,
                teamsWithExplicitMembers,
                explicitMemberCount,
                operatorGroupConfigured,
                explicitOperatorCount
            }
        };
    }

    private static long? TryReadResourceCount(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var dataElem)
                && dataElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if ((item.TryGetProperty("Count", out var countProp) || item.TryGetProperty("count_", out countProp))
                        && countProp.ValueKind == JsonValueKind.Number
                        && countProp.TryGetInt64(out var parsed))
                    {
                        return parsed;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Count is informational; HTTP 2xx already proves Reader accessibility.
        }

        return null;
    }
}
