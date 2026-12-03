using System.Text.Json.Serialization;
using Canopy.Core.ThreatIntel;

namespace Canopy.Core.Inventory;

/// <summary>
/// Explainable risk rating for a compute resource or a whole workload. Every level comes with the
/// reasons that produced it, so owners can see why something was flagged.
/// </summary>
public sealed class WorkloadRisk
{
    public const string Critical = "Critical";
    public const string High = "High";
    public const string Medium = "Medium";
    public const string Low = "Low";
    public const string None = "None";

    public static readonly string[] Levels = [Critical, High, Medium, Low, None];

    [JsonPropertyName("level")]
    public string Level { get; set; } = None;

    [JsonPropertyName("reasons")]
    public List<string> Reasons { get; set; } = new();

    public static int Rank(string level) => level switch
    {
        Critical => 4,
        High => 3,
        Medium => 2,
        Low => 1,
        _ => 0
    };

    public static WorkloadRisk ForResource(ComputeProfile compute)
    {
        var risk = new WorkloadRisk();
        var exposed = compute.IsInternetExposed;
        var direct = compute.Network.Exposure == NetworkProfile.ExposureInternetDirect;

        void Raise(string level, string reason)
        {
            if (Rank(level) > Rank(risk.Level))
            {
                risk.Level = level;
            }

            if (!risk.Reasons.Contains(reason))
            {
                risk.Reasons.Add(reason);
            }
        }

        foreach (var rt in compute.Runtimes)
        {
            var label = $"{rt.Lifecycle?.Label ?? rt.Stack} {rt.Version}";
            var v = rt.Vulnerabilities;

            if (v is { Kev: > 0 })
            {
                Raise(exposed ? Critical : High, $"{label}: {v.Kev} known-exploited CVE{(v.Kev == 1 ? "" : "s")} (CISA KEV)");
            }

            if (rt.Lifecycle?.Status == LifecycleStatus.EndOfLife)
            {
                Raise(exposed ? High : Medium, $"{label} is end of life{(rt.Lifecycle.EolDate is { } d ? $" since {d}" : string.Empty)}");
            }
            else if (rt.Lifecycle?.Status == LifecycleStatus.EndingSoon)
            {
                Raise(Low, $"{label} reaches end of life on {rt.Lifecycle.EolDate}");
            }

            if (v is { Critical: > 0 } || v is { High: > 0 })
            {
                var count = v.Critical + v.High;
                var note = v.AssumedPatch ? " unfixed on latest patch" : string.Empty;
                Raise(exposed ? High : Medium, $"{label}: {count} critical/high CVE{(count == 1 ? "" : "s")}{note}");
            }
        }

        if (direct)
        {
            Raise(Low, "Reachable from any internet address");
        }

        if (compute.Network.HttpsOnly == false && exposed)
        {
            Raise(Medium, "Accepts plain HTTP");
        }

        if (compute.Network.MinTlsVersion is "1.0" or "1.1" && exposed)
        {
            Raise(Medium, $"Allows TLS {compute.Network.MinTlsVersion}");
        }

        if (string.Equals(compute.Network.FtpsState, "AllAllowed", StringComparison.OrdinalIgnoreCase))
        {
            Raise(Low, "Plain FTP deployment endpoint enabled");
        }

        return risk;
    }

    public static WorkloadRisk Combine(IEnumerable<ComputeProfile?> computes)
    {
        var combined = new WorkloadRisk();
        foreach (var compute in computes)
        {
            if (compute is null)
            {
                continue;
            }

            var r = ForResource(compute);
            if (Rank(r.Level) > Rank(combined.Level))
            {
                combined.Level = r.Level;
            }

            foreach (var reason in r.Reasons)
            {
                if (!combined.Reasons.Contains(reason))
                {
                    combined.Reasons.Add(reason);
                }
            }
        }

        return combined;
    }
}
