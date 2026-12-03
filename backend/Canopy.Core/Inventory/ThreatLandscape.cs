using System.Text.Json.Serialization;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Canopy.Core.ThreatIntel;

namespace Canopy.Core.Inventory;

public sealed class CatalogEntry
{
    [JsonPropertyName("resourceId")]
    public string ResourceId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("workloadId")]
    public string WorkloadId { get; set; } = string.Empty;

    [JsonPropertyName("workloadName")]
    public string WorkloadName { get; set; } = string.Empty;

    [JsonPropertyName("subscription")]
    public string Subscription { get; set; } = string.Empty;

    [JsonPropertyName("team")]
    public string? Team { get; set; }

    [JsonPropertyName("criticality")]
    public string? Criticality { get; set; }

    [JsonPropertyName("compute")]
    public ComputeProfile Compute { get; set; } = new();

    [JsonPropertyName("risk")]
    public WorkloadRisk Risk { get; set; } = new();
}

public sealed class RuntimeGroup
{
    [JsonPropertyName("stack")]
    public string Stack { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("lifecycle")]
    public LifecycleStatus? Lifecycle { get; set; }

    [JsonPropertyName("vulnerabilities")]
    public VulnerabilitySummary? Vulnerabilities { get; set; }

    [JsonPropertyName("resourceCount")]
    public int ResourceCount { get; set; }

    [JsonPropertyName("internetExposedCount")]
    public int InternetExposedCount { get; set; }

    [JsonPropertyName("workloads")]
    public List<string> Workloads { get; set; } = new();
}

public sealed class TopVulnerability
{
    [JsonPropertyName("vulnerability")]
    public VulnerabilityRef Vulnerability { get; set; } = new();

    [JsonPropertyName("runtimes")]
    public List<string> Runtimes { get; set; } = new();

    [JsonPropertyName("resourceCount")]
    public int ResourceCount { get; set; }

    [JsonPropertyName("internetExposedCount")]
    public int InternetExposedCount { get; set; }
}

public sealed class ThreatLandscapeSummary
{
    [JsonPropertyName("computeResources")]
    public int ComputeResources { get; set; }

    [JsonPropertyName("internetExposed")]
    public int InternetExposed { get; set; }

    [JsonPropertyName("endOfLifeRuntimes")]
    public int EndOfLifeRuntimes { get; set; }

    [JsonPropertyName("endingSoonRuntimes")]
    public int EndingSoonRuntimes { get; set; }

    [JsonPropertyName("knownExploited")]
    public int KnownExploited { get; set; }

    [JsonPropertyName("criticalOrHigh")]
    public int CriticalOrHigh { get; set; }

    [JsonPropertyName("riskCounts")]
    public Dictionary<string, int> RiskCounts { get; set; } = new();

    [JsonPropertyName("exposure")]
    public Dictionary<string, int> Exposure { get; set; } = new();
}

public sealed class ThreatLandscapeResponse
{
    [JsonPropertyName("summary")]
    public ThreatLandscapeSummary Summary { get; set; } = new();

    [JsonPropertyName("runtimes")]
    public List<RuntimeGroup> Runtimes { get; set; } = new();

    [JsonPropertyName("topVulnerabilities")]
    public List<TopVulnerability> TopVulnerabilities { get; set; } = new();

    [JsonPropertyName("resources")]
    public List<CatalogEntry> Resources { get; set; } = new();

    [JsonPropertyName("sources")]
    public Dictionary<string, string?> Sources { get; set; } = new();

    [JsonPropertyName("lastScan")]
    public string? LastScan { get; set; }
}

/// <summary>Aggregates per-resource compute catalogue entries into a workload-scoped threat landscape.</summary>
public static class ThreatLandscapeBuilder
{
    public const int TopVulnerabilityLimit = 15;

    public static ThreatLandscapeResponse Build(
        IEnumerable<WorkloadView> workloads,
        CanopyConfig cfg,
        ThreatIntelService? intel,
        string? lastScan)
    {
        var entries = new List<CatalogEntry>();
        foreach (var w in workloads)
        {
            foreach (var m in w.Members)
            {
                if (m.Compute is null)
                {
                    continue;
                }

                entries.Add(new CatalogEntry
                {
                    ResourceId = m.Id,
                    Name = m.Name,
                    Kind = m.Kind,
                    WorkloadId = w.Id,
                    WorkloadName = w.Name,
                    Subscription = w.Sub,
                    Team = w.Assigned,
                    Criticality = w.Criticality ?? w.SuggestedCriticality,
                    Compute = m.Compute,
                    Risk = WorkloadRisk.ForResource(m.Compute)
                });
            }
        }

        entries = entries
            .OrderByDescending(e => WorkloadRisk.Rank(e.Risk.Level))
            .ThenBy(e => e.WorkloadName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var runtimeGroups = new Dictionary<string, RuntimeGroup>(StringComparer.Ordinal);
        var vulns = new Dictionary<string, (VulnerabilityRef V, HashSet<string> Runtimes, HashSet<string> Resources, HashSet<string> Exposed)>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            var exposed = e.Compute.IsInternetExposed;
            foreach (var rt in e.Compute.Runtimes)
            {
                if (!runtimeGroups.TryGetValue(rt.Key, out var g))
                {
                    runtimeGroups[rt.Key] = g = new RuntimeGroup
                    {
                        Stack = rt.Stack,
                        Label = rt.Lifecycle?.Label ?? intel?.Lifecycle.LabelFor(rt.Stack) ?? rt.Stack,
                        Version = rt.Version,
                        Lifecycle = rt.Lifecycle,
                        Vulnerabilities = rt.Vulnerabilities
                    };
                }

                g.ResourceCount++;
                if (exposed)
                {
                    g.InternetExposedCount++;
                }

                if (!g.Workloads.Contains(e.WorkloadName))
                {
                    g.Workloads.Add(e.WorkloadName);
                }

                foreach (var v in rt.Vulnerabilities?.Top ?? [])
                {
                    if (!vulns.TryGetValue(v.Id, out var agg))
                    {
                        vulns[v.Id] = agg = (v, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                    }

                    agg.Runtimes.Add($"{g.Label} {rt.Version}");
                    agg.Resources.Add(e.ResourceId);
                    if (exposed)
                    {
                        agg.Exposed.Add(e.ResourceId);
                    }
                }
            }
        }

        var top = ThreatIntelService.Prioritize(vulns.Values.Select(x => x.V))
            .Take(TopVulnerabilityLimit)
            .Select(v =>
            {
                var agg = vulns[v.Id];
                return new TopVulnerability
                {
                    Vulnerability = v,
                    Runtimes = agg.Runtimes.OrderBy(x => x, StringComparer.Ordinal).ToList(),
                    ResourceCount = agg.Resources.Count,
                    InternetExposedCount = agg.Exposed.Count
                };
            })
            .OrderByDescending(t => t.Vulnerability.Kev)
            .ThenByDescending(t => t.InternetExposedCount)
            .ThenByDescending(t => t.Vulnerability.Cvss ?? 0)
            .ToList();

        var allRuntimes = entries.SelectMany(e => e.Compute.Runtimes).ToList();
        var summary = new ThreatLandscapeSummary
        {
            ComputeResources = entries.Count,
            InternetExposed = entries.Count(e => e.Compute.IsInternetExposed),
            EndOfLifeRuntimes = allRuntimes.Count(r => r.Lifecycle?.Status == LifecycleStatus.EndOfLife),
            EndingSoonRuntimes = allRuntimes.Count(r => r.Lifecycle?.Status == LifecycleStatus.EndingSoon),
            KnownExploited = vulns.Values.Count(v => v.V.Kev),
            CriticalOrHigh = vulns.Values.Count(v => v.V.Severity is "critical" or "high"),
            RiskCounts = WorkloadRisk.Levels.ToDictionary(l => l, l => entries.Count(e => e.Risk.Level == l)),
            Exposure = NetworkProfile.ExposureOrder.ToDictionary(x => x, x => entries.Count(e => e.Compute.Network.Exposure == x))
        };

        return new ThreatLandscapeResponse
        {
            Summary = summary,
            Runtimes = runtimeGroups.Values
                .OrderByDescending(g => LifecycleRank(g.Lifecycle?.Status))
                .ThenByDescending(g => g.Vulnerabilities?.Kev ?? 0)
                .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(g => g.Version, StringComparer.Ordinal)
                .ToList(),
            TopVulnerabilities = top,
            Resources = entries,
            Sources = new Dictionary<string, string?>
            {
                ["inventory"] = "Azure Resource Graph",
                ["lifecycle"] = intel is null ? null : $"{intel.Lifecycle.Source} (snapshot {intel.Lifecycle.AsOf})",
                ["vulnerabilities"] = intel?.FeedName
            },
            LastScan = lastScan
        };
    }

    private static int LifecycleRank(string? status) => status switch
    {
        LifecycleStatus.EndOfLife => 3,
        LifecycleStatus.EndingSoon => 2,
        LifecycleStatus.Unknown => 1,
        _ => 0
    };
}
