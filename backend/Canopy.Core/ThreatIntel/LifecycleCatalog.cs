using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Canopy.Core.Inventory;

namespace Canopy.Core.ThreatIntel;

public sealed class LifecycleCatalog
{
    public const int EndingSoonDays = 180;
    private readonly Dictionary<string, Product> _products;

    public string AsOf { get; }
    public string Source { get; }

    private LifecycleCatalog(Snapshot snapshot)
    {
        AsOf = snapshot.AsOf;
        Source = snapshot.Source;
        _products = snapshot.Products;
        foreach (var p in _products.Values)
            foreach (var c in p.Cycles)
                if (c.Eol is not null && DateTimeOffset.TryParse(c.Eol, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    c.ParsedEol = dt;
    }

    public static LifecycleCatalog LoadBundled()
    {
        using var stream = typeof(LifecycleCatalog).Assembly.GetManifestResourceStream("Canopy.Core.ThreatIntel.lifecycle.json")
            ?? throw new InvalidOperationException("Bundled lifecycle snapshot missing");
        return Parse(stream);
    }

    public static LifecycleCatalog Parse(Stream json) =>
        new(JsonSerializer.Deserialize<Snapshot>(json) ?? throw new InvalidOperationException("Lifecycle snapshot could not be parsed"));

    public string LabelFor(string stack) => _products.TryGetValue(stack, out var p) ? p.Label : stack;

    public Cycle? FindCycle(string stack, string version)
    {
        if (!_products.TryGetValue(stack, out var product) || string.IsNullOrEmpty(version)) return null;
        Cycle? best = null;
        foreach (var c in product.Cycles)
            if ((version == c.Name || (version.Length > c.Name.Length && version[c.Name.Length] == '.' && version.StartsWith(c.Name, StringComparison.Ordinal)))
                && (best is null || c.Name.Length > best.Name.Length))
                best = c;
        return best;
    }

    public LifecycleStatus Evaluate(string stack, string version, DateTimeOffset now)
    {
        var status = new LifecycleStatus { Label = LabelFor(stack) };
        var cycle = FindCycle(stack, version);
        if (cycle is null) return status;

        status.Cycle = cycle.Name;
        status.EolDate = cycle.Eol;
        status.LatestPatch = cycle.Latest;
        status.Status = cycle.EolReached ? LifecycleStatus.EndOfLife
            : cycle.ParsedEol is { } eol
                ? (eol <= now ? LifecycleStatus.EndOfLife : eol <= now.AddDays(EndingSoonDays) ? LifecycleStatus.EndingSoon : LifecycleStatus.Supported)
            : LifecycleStatus.Supported;
        return status;
    }

    public sealed class Snapshot
    {
        [JsonPropertyName("asOf")] public string AsOf { get; set; } = string.Empty;
        [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
        [JsonPropertyName("products")] public Dictionary<string, Product> Products { get; set; } = new();
    }

    public sealed class Product
    {
        [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
        [JsonPropertyName("cycles")] public List<Cycle> Cycles { get; set; } = new();
    }

    public sealed class Cycle
    {
        [JsonPropertyName("cycle")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("eol")] public string? Eol { get; set; }
        [JsonPropertyName("eolReached")] public bool EolReached { get; set; }
        [JsonPropertyName("latest")] public string? Latest { get; set; }
        [JsonPropertyName("lts")] public bool Lts { get; set; }
        [JsonIgnore] internal DateTimeOffset? ParsedEol { get; set; }
    }
}
