using System.Globalization;
using System.Text.Json;
using Canopy.Core.Data;
using Canopy.Core.Inventory;

namespace Canopy.Core.ThreatIntel;

/// <summary>
/// Enriches compute profiles with runtime lifecycle (bundled snapshot) and known vulnerabilities
/// (cve.now, cached in the ledger <c>meta</c> table). Upstream failures degrade to stale cache or "unavailable".
/// </summary>
public sealed class ThreatIntelService
{
    public const int TopFindings = 5;
    private const string CachePrefix = "intel:v1:";

    private readonly IVulnerabilityFeed? _feed;
    private readonly ILedgerRepository? _repository;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _ttl;

    public ThreatIntelService(
        IVulnerabilityFeed? feed,
        LifecycleCatalog lifecycle,
        ILedgerRepository? repository = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? cacheTtl = null)
    {
        _feed = feed;
        Lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _repository = repository;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _ttl = cacheTtl ?? TimeSpan.FromHours(24);
    }

    public LifecycleCatalog Lifecycle { get; }

    public string? FeedName => _feed?.Name;

    public async Task EnrichAsync(IEnumerable<ComputeProfile> profiles, CancellationToken ct = default)
    {
        var now = _utcNow();
        var runtimes = profiles.SelectMany(p => p.Runtimes).ToList();
        var resolved = new Dictionary<string, VulnerabilitySummary>(StringComparer.Ordinal);
        var feedBlocked = false;

        foreach (var runtime in runtimes)
        {
            runtime.Lifecycle = Lifecycle.Evaluate(runtime.Stack, runtime.Version, now);

            if (!resolved.TryGetValue(runtime.Key, out var summary))
            {
                (summary, feedBlocked) = await ResolveAsync(runtime, feedBlocked, now, ct);
                resolved[runtime.Key] = summary;
            }

            runtime.Vulnerabilities = summary;
        }
    }

    private async Task<(VulnerabilitySummary Summary, bool FeedBlocked)> ResolveAsync(
        RuntimeRef runtime,
        bool feedBlocked,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (_feed is null)
        {
            return (new VulnerabilitySummary { Status = VulnerabilitySummary.StatusDisabled }, feedBlocked);
        }

        var (checkedVersion, assumed) = ResolveCheckVersion(runtime);
        if (!_feed.Supports(runtime.Stack) || checkedVersion is null)
        {
            return (new VulnerabilitySummary { Source = _feed.Name, Status = VulnerabilitySummary.StatusNotCovered }, feedBlocked);
        }

        var cacheKey = $"{CachePrefix}{_feed.Name}:{runtime.Stack}@{checkedVersion}";
        var cached = ReadCache(cacheKey);
        if (cached is not null && cached.AsOf is not null
            && DateTimeOffset.TryParse(cached.AsOf, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var asOf)
            && now - asOf < _ttl)
        {
            return (Summarize(cached.Items, checkedVersion, assumed, cached.AsOf), feedBlocked);
        }

        if (!feedBlocked)
        {
            try
            {
                var items = await _feed.LookupAsync(runtime.Stack, checkedVersion, ct);
                var stamp = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
                WriteCache(cacheKey, new CacheEntry { AsOf = stamp, Items = items });
                return (Summarize(items, checkedVersion, assumed, stamp), feedBlocked);
            }
            catch (VulnerabilityFeedException ex)
            {
                // Stop calling the feed for the rest of this scan once it is rate limiting us.
                feedBlocked = ex.RateLimited;
            }
        }

        if (cached is not null)
        {
            return (Summarize(cached.Items, checkedVersion, assumed, cached.AsOf), feedBlocked);
        }

        return (new VulnerabilitySummary
        {
            Source = _feed.Name,
            Status = VulnerabilitySummary.StatusUnavailable,
            CheckedVersion = checkedVersion,
            AssumedPatch = assumed
        }, feedBlocked);
    }

    /// <summary>
    /// Exact patch versions (three or more components, e.g. from an image tag) are checked as-is. Platform-managed
    /// runtimes only expose major.minor, so the latest patch of that release line is assumed — the result then shows
    /// advisories that remain unfixed on the line, which for end-of-life lines is exactly the residual risk.
    /// </summary>
    internal (string? Version, bool Assumed) ResolveCheckVersion(RuntimeRef runtime)
    {
        var parts = runtime.Version.Split('.');
        if (parts.Length >= 3)
        {
            return (runtime.Version, false);
        }

        var latest = runtime.Lifecycle?.LatestPatch ?? Lifecycle.FindCycle(runtime.Stack, runtime.Version)?.Latest;
        return string.IsNullOrEmpty(latest) ? (null, true) : (latest, true);
    }

    internal static VulnerabilitySummary Summarize(List<VulnerabilityRef> items, string checkedVersion, bool assumed, string? asOf, string? source = null)
    {
        return new VulnerabilitySummary
        {
            Source = source ?? "cve.now",
            Status = VulnerabilitySummary.StatusChecked,
            CheckedVersion = checkedVersion,
            AssumedPatch = assumed,
            AsOf = asOf,
            Total = items.Count,
            Critical = items.Count(i => i.Severity == "critical"),
            High = items.Count(i => i.Severity == "high"),
            Kev = items.Count(i => i.Kev),
            Exploited = items.Count(i => i.Exploit),
            Top = Prioritize(items).Take(TopFindings).ToList()
        };
    }

    public static IEnumerable<VulnerabilityRef> Prioritize(IEnumerable<VulnerabilityRef> items) =>
        items
            .OrderByDescending(i => i.Kev)
            .ThenByDescending(i => i.Exploit)
            .ThenByDescending(i => i.Cvss ?? 0)
            .ThenBy(i => i.Id, StringComparer.Ordinal);

    private CacheEntry? ReadCache(string key)
    {
        var json = _repository?.GetMeta(key);
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<CacheEntry>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteCache(string key, CacheEntry entry)
    {
        _repository?.RunInTransaction(tx => tx.SetMeta(key, CanonicalJson.Dump(entry)));
    }

    private sealed class CacheEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("asOf")]
        public string? AsOf { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("items")]
        public List<VulnerabilityRef> Items { get; set; } = new();
    }
}

public static class ThreatIntelFactory
{
    /// <summary>
    /// CANOPY_CVE_FEED: "cvenow" (default in azure mode), "demo" (default in demo mode: offline snapshot), or "off".
    /// CANOPY_CVE_NOW_URL overrides the base URL; CANOPY_CVE_CACHE_HOURS sets the cache TTL (default 24).
    /// </summary>
    public static ThreatIntelService Create(
        string mode,
        ILedgerRepository repository,
        Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var choice = (getEnv("CANOPY_CVE_FEED") ?? (mode == "azure" ? "cvenow" : "demo")).Trim().ToLowerInvariant();
        IVulnerabilityFeed? feed = choice switch
        {
            "cvenow" or "cve.now" => new CveNowFeed(baseUrl: ValidatedUrl(getEnv("CANOPY_CVE_NOW_URL"))),
            "demo" => StaticVulnerabilityFeed.LoadBundledDemo(),
            "off" or "none" or "false" => null,
            _ => throw new ArgumentException("CANOPY_CVE_FEED must be cvenow, demo, or off")
        };

        var ttl = int.TryParse(getEnv("CANOPY_CVE_CACHE_HOURS"), out var hours) && hours > 0
            ? TimeSpan.FromHours(hours)
            : TimeSpan.FromHours(24);

        return new ThreatIntelService(feed, LifecycleCatalog.LoadBundled(), repository, cacheTtl: ttl);
    }

    private static string? ValidatedUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("CANOPY_CVE_NOW_URL must be an absolute HTTPS URL");
        }

        return uri.ToString().TrimEnd('/');
    }
}
