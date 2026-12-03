using System.Text.Json.Serialization;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Canopy.Core.ThreatIntel;

namespace Canopy.Core.Inventory;

public sealed class CatalogEntry
{
    [JsonPropertyName("resourceId")] public string ResourceId { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("workloadId")] public string WorkloadId { get; set; } = string.Empty;
    [JsonPropertyName("workloadName")] public string WorkloadName { get; set; } = string.Empty;
    [JsonPropertyName("subscription")] public string Subscription { get; set; } = string.Empty;
    [JsonPropertyName("team")] public string? Team { get; set; }
    [JsonPropertyName("criticality")] public string? Criticality { get; set; }
    [JsonPropertyName("compute")] public ComputeProfile Compute { get; set; } = new();
    [JsonPropertyName("risk")] public WorkloadRisk Risk { get; set; } = new();
}

public sealed class RuntimeGroup
{
    [JsonPropertyName("stack")] public string Stack { get; set; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("lifecycle")] public LifecycleStatus? Lifecycle { get; set; }
    [JsonPropertyName("vulnerabilities")] public VulnerabilitySummary? Vulnerabilities { get; set; }
    [JsonPropertyName("resourceCount")] public int ResourceCount { get; set; }
    [JsonPropertyName("internetExposedCount")] public int InternetExposedCount { get; set; }
    [JsonPropertyName("workloads")] public List<string> Workloads { get; set; } = new();
}

public sealed class TopVulnerability
{
    [JsonPropertyName("vulnerability")] public VulnerabilityRef Vulnerability { get; set; } = new();
    [JsonPropertyName("runtimes")] public List<string> Runtimes { get; set; } = new();
    [JsonPropertyName("resourceCount")] public int ResourceCount { get; set; }
    [JsonPropertyName("internetExposedCount")] public int InternetExposedCount { get; set; }
}

public sealed class ThreatLandscapeSummary
{
    [JsonPropertyName("computeResources")] public int ComputeResources { get; set; }
    [JsonPropertyName("internetExposed")] public int InternetExposed { get; set; }
    [JsonPropertyName("endOfLifeRuntimes")] public int EndOfLifeRuntimes { get; set; }
    [JsonPropertyName("endingSoonRuntimes")] public int EndingSoonRuntimes { get; set; }
    [JsonPropertyName("knownExploited")] public int KnownExploited { get; set; }
    [JsonPropertyName("criticalOrHigh")] public int CriticalOrHigh { get; set; }
    [JsonPropertyName("riskCounts")] public Dictionary<string, int> RiskCounts { get; set; } = new();
    [JsonPropertyName("exposure")] public Dictionary<string, int> Exposure { get; set; } = new();
}

public sealed class ThreatLandscapeResponse
{
    [JsonPropertyName("summary")] public ThreatLandscapeSummary Summary { get; set; } = new();
    [JsonPropertyName("runtimes")] public List<RuntimeGroup> Runtimes { get; set; } = new();
    [JsonPropertyName("topVulnerabilities")] public List<TopVulnerability> TopVulnerabilities { get; set; } = new();
    [JsonPropertyName("resources")] public List<CatalogEntry> Resources { get; set; } = new();
    [JsonPropertyName("sources")] public Dictionary<string, string?> Sources { get; set; } = new();
    [JsonPropertyName("lastScan")] public string? LastScan { get; set; }
}

public static class ThreatLandscapeBuilder
{
    public const int TopVulnerabilityLimit = 15;

    public static ThreatLandscapeResponse Build(
        IEnumerable<WorkloadView> workloads, CanopyConfig cfg, ThreatIntelService? intel, string? lastScan)
    {
        var entries = new List<CatalogEntry>();
        var riskCounts = WorkloadRisk.Levels.ToDictionary(l => l, _ => 0, StringComparer.Ordinal);
        var expCounts = NetworkProfile.ExposureOrder.ToDictionary(x => x, _ => 0, StringComparer.Ordinal);
        var runtimeGroups = new Dictionary<string, (RuntimeGroup Group, HashSet<string> Workloads)>(StringComparer.Ordinal);
        var vulns = new Dictionary<string, (VulnerabilityRef V, HashSet<string> Runtimes, HashSet<string> Resources, HashSet<string> Exposed)>(StringComparer.OrdinalIgnoreCase);

        int internetExposed = 0, eolCount = 0, endingSoonCount = 0;

        foreach (var w in workloads)
        {
            // INV-R6 fix: honour confirmed workload exclusions consistently with WorkloadView.Risk.
            var excluded = w.Exclusions.Count > 0 ? w.Exclusions.ToHashSet(StringComparer.Ordinal) : null;
            foreach (var m in w.Members)
            {
                if (m.Compute is null || (excluded is not null && excluded.Contains(m.Id))) continue;
                var risk = WorkloadRisk.ForResource(m.Compute);
                var entry = new CatalogEntry
                {
                    ResourceId = m.Id, Name = m.Name, Kind = m.Kind, WorkloadId = w.Id, WorkloadName = w.Name,
                    Subscription = w.Sub, Team = w.Assigned, Criticality = w.Criticality ?? w.SuggestedCriticality,
                    Compute = m.Compute, Risk = risk
                };
                entries.Add(entry);

                if (riskCounts.ContainsKey(risk.Level)) riskCounts[risk.Level]++;
                if (expCounts.ContainsKey(m.Compute.Network.Exposure)) expCounts[m.Compute.Network.Exposure]++;
                var exposed = m.Compute.IsInternetExposed;
                if (exposed) internetExposed++;

                foreach (var rt in m.Compute.Runtimes)
                {
                    if (rt.Lifecycle?.Status == LifecycleStatus.EndOfLife) eolCount++;
                    else if (rt.Lifecycle?.Status == LifecycleStatus.EndingSoon) endingSoonCount++;

                    if (!runtimeGroups.TryGetValue(rt.Key, out var rg))
                    {
                        rg = (new RuntimeGroup
                        {
                            Stack = rt.Stack, Label = rt.Lifecycle?.Label ?? intel?.Lifecycle.LabelFor(rt.Stack) ?? rt.Stack,
                            Version = rt.Version, Lifecycle = rt.Lifecycle, Vulnerabilities = rt.Vulnerabilities
                        }, new HashSet<string>(StringComparer.Ordinal));
                        runtimeGroups[rt.Key] = rg;
                    }

                    rg.Group.ResourceCount++;
                    if (exposed) rg.Group.InternetExposedCount++;
                    if (rg.Workloads.Add(w.Name)) rg.Group.Workloads.Add(w.Name);

                    if (rt.Vulnerabilities?.Top is { Count: > 0 } topList)
                    {
                        var rtLabel = $"{rg.Group.Label} {rt.Version}";
                        foreach (var v in topList)
                        {
                            if (!vulns.TryGetValue(v.Id, out var agg))
                                vulns[v.Id] = agg = (v, new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                            agg.Runtimes.Add(rtLabel);
                            agg.Resources.Add(m.Id);
                            if (exposed) agg.Exposed.Add(m.Id);
                        }
                    }
                }
            }
        }

        entries.Sort(static (a, b) =>
        {
            var c = WorkloadRisk.Rank(b.Risk.Level).CompareTo(WorkloadRisk.Rank(a.Risk.Level));
            if (c != 0) return c;
            c = string.Compare(a.WorkloadName, b.WorkloadName, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        // INV-T1 fix: rank by (Kev, InternetExposedCount, Exploit, Cvss, Id) BEFORE Take(TopVulnerabilityLimit).
        var top = vulns.Values
            .OrderByDescending(x => x.V.Kev)
            .ThenByDescending(x => x.Exposed.Count)
            .ThenByDescending(x => x.V.Exploit)
            .ThenByDescending(x => x.V.Cvss ?? 0)
            .ThenBy(x => x.V.Id, StringComparer.Ordinal)
            .Take(TopVulnerabilityLimit)
            .Select(x => new TopVulnerability
            {
                Vulnerability = x.V,
                Runtimes = x.Runtimes.OrderBy(r => r, StringComparer.Ordinal).ToList(),
                ResourceCount = x.Resources.Count,
                InternetExposedCount = x.Exposed.Count
            })
            .ToList();

        return new ThreatLandscapeResponse
        {
            Summary = new ThreatLandscapeSummary
            {
                ComputeResources = entries.Count,
                InternetExposed = internetExposed,
                EndOfLifeRuntimes = eolCount,
                EndingSoonRuntimes = endingSoonCount,
                KnownExploited = vulns.Values.Count(v => v.V.Kev),
                CriticalOrHigh = vulns.Values.Count(v => v.V.Severity is "critical" or "high"),
                RiskCounts = riskCounts,
                Exposure = expCounts
            },
            Runtimes = runtimeGroups.Values.Select(x => x.Group)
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
