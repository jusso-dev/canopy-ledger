using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Canopy.Core.Inventory;

public sealed class RuntimeRef
{
    [JsonPropertyName("stack")] public string Stack { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("raw")] public string Raw { get; set; } = string.Empty;
    [JsonPropertyName("lifecycle")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LifecycleStatus? Lifecycle { get; set; }
    [JsonPropertyName("vulnerabilities")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public VulnerabilitySummary? Vulnerabilities { get; set; }
    [JsonIgnore] public string Key => $"{Stack}@{Version}";
}

public sealed class LifecycleStatus
{
    public const string Supported = "Supported";
    public const string EndingSoon = "Ending soon";
    public const string EndOfLife = "End of life";
    public const string Unknown = "Unknown";

    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = Unknown;
    [JsonPropertyName("cycle")] public string? Cycle { get; set; }
    [JsonPropertyName("eolDate")] public string? EolDate { get; set; }
    [JsonPropertyName("latestPatch")] public string? LatestPatch { get; set; }
}

public sealed class VulnerabilityRef
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("severity")] public string Severity { get; set; } = "unknown";
    [JsonPropertyName("cvss")] public double? Cvss { get; set; }
    [JsonPropertyName("kev")] public bool Kev { get; set; }
    [JsonPropertyName("exploit")] public bool Exploit { get; set; }
    [JsonPropertyName("fixedIn")] public List<string> FixedIn { get; set; } = new();
    [JsonPropertyName("url")] public string? Url { get; set; }
}

public sealed class VulnerabilitySummary
{
    public const string StatusChecked = "checked";
    public const string StatusNotCovered = "not covered";
    public const string StatusUnavailable = "unavailable";
    public const string StatusDisabled = "disabled";

    [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = StatusDisabled;
    [JsonPropertyName("checkedVersion")] public string? CheckedVersion { get; set; }
    [JsonPropertyName("assumedPatch")] public bool AssumedPatch { get; set; }
    [JsonPropertyName("asOf")] public string? AsOf { get; set; }
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("critical")] public int Critical { get; set; }
    [JsonPropertyName("high")] public int High { get; set; }
    [JsonPropertyName("kev")] public int Kev { get; set; }
    [JsonPropertyName("exploited")] public int Exploited { get; set; }
    [JsonPropertyName("top")] public List<VulnerabilityRef> Top { get; set; } = new();
}

public sealed class NetworkProfile
{
    public const string ExposureInternetDirect = "Internet (direct)";
    public const string ExposureInternetRestricted = "Internet (IP restricted)";
    public const string ExposureViaGateway = "Internet via gateway";
    public const string ExposurePrivate = "Private";
    public const string ExposureUnknown = "Unknown";

    public static readonly string[] ExposureOrder =
        [ExposureInternetDirect, ExposureInternetRestricted, ExposureViaGateway, ExposurePrivate, ExposureUnknown];

    [JsonPropertyName("exposure")] public string Exposure { get; set; } = ExposureUnknown;
    [JsonPropertyName("httpsOnly")] public bool? HttpsOnly { get; set; }
    [JsonPropertyName("minTlsVersion")] public string? MinTlsVersion { get; set; }
    [JsonPropertyName("ftpsState")] public string? FtpsState { get; set; }
    [JsonPropertyName("ipRestrictionCount")] public int? IpRestrictionCount { get; set; }
    [JsonPropertyName("allowsAllIps")] public bool? AllowsAllIps { get; set; }
    [JsonPropertyName("vnetSubnetId")] public string? VnetSubnetId { get; set; }
    [JsonPropertyName("publicIp")] public bool? PublicIp { get; set; }
    [JsonPropertyName("ingressGateways")] public List<string> IngressGateways { get; set; } = new();
    [JsonPropertyName("paths")] public List<string> Paths { get; set; } = new();
}

public sealed class ComputeProfile
{
    private static readonly JsonSerializerOptions StorageOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [JsonPropertyName("hostingKind")] public string HostingKind { get; set; } = "Unknown";
    [JsonPropertyName("os")] public string? Os { get; set; }
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    [JsonPropertyName("identity")] public string? Identity { get; set; }
    [JsonPropertyName("runtimes")] public List<RuntimeRef> Runtimes { get; set; } = new();
    [JsonPropertyName("images")] public List<string> Images { get; set; } = new();
    [JsonPropertyName("network")] public NetworkProfile Network { get; set; } = new();
    [JsonPropertyName("provenance")] public List<string> Provenance { get; set; } = new();

    public static string? Serialize(ComputeProfile? profile) =>
        profile is null ? null : JsonSerializer.Serialize(profile, StorageOptions);

    public static ComputeProfile? Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        try { return JsonSerializer.Deserialize<ComputeProfile>(stored); }
        catch (JsonException) { return null; }
    }

    public object SignatureMaterial() => new object[]
    {
        Runtimes.Select(r => $"{r.Key}:{(r.Lifecycle?.Status == LifecycleStatus.EndOfLife ? "eol" : "ok")}")
            .OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        Images.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        Network.Exposure
    };

    public bool IsInternetExposed =>
        Network.Exposure is NetworkProfile.ExposureInternetDirect
            or NetworkProfile.ExposureInternetRestricted
            or NetworkProfile.ExposureViaGateway;
}
