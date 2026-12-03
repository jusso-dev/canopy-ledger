using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Canopy.Core.Config;

public sealed class TeamConfig
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("contact")] public string Contact { get; set; } = string.Empty;
    [JsonPropertyName("members")] public List<string> Members { get; set; } = new();
    [JsonPropertyName("entra_group_id")] public string? EntraGroupId { get; set; }
    [JsonPropertyName("workflow_env")] public string WorkflowEnv { get; set; } = string.Empty;
}

public sealed class TagKeysConfig
{
    [JsonPropertyName("owner")] public string Owner { get; set; } = string.Empty;
    [JsonPropertyName("classification")] public string Classification { get; set; } = string.Empty;
    [JsonPropertyName("criticality")] public string Criticality { get; set; } = string.Empty;

    public IReadOnlyDictionary<string, string> AsDictionary() =>
        new Dictionary<string, string> { ["owner"] = Owner, ["classification"] = Classification, ["criticality"] = Criticality };
    public IReadOnlyList<string> Values() => [Owner, Classification, Criticality];
}

public sealed class CanopyConfig
{
    [JsonPropertyName("teams")] public Dictionary<string, TeamConfig> Teams { get; set; } = new();
    [JsonPropertyName("operators")] public List<string> Operators { get; set; } = new();
    [JsonPropertyName("operator_group_id")] public string? OperatorGroupId { get; set; }
    [JsonPropertyName("subscriptions")] public List<string> Subscriptions { get; set; } = new();
    [JsonPropertyName("review_days")] public int ReviewDays { get; set; } = 90;
    [JsonPropertyName("reminder_days")] public int? ReminderDays { get; set; }
    [JsonPropertyName("escalation_days")] public int? EscalationDays { get; set; }
    [JsonPropertyName("escalation_workflow_env")] public string? EscalationWorkflowEnv { get; set; }
    [JsonPropertyName("tag_keys")] public TagKeysConfig TagKeys { get; set; } = new();
    [JsonPropertyName("classification")] public Dictionary<string, string> Classification { get; set; } = new();
    [JsonPropertyName("criticality")] public Dictionary<string, string> Criticality { get; set; } = new();
    [JsonPropertyName("tenant_id")] public string? TenantId { get; set; }
    [JsonPropertyName("public_url")] public string? PublicUrl { get; set; }
    [JsonPropertyName("managed_identity_client_id")] public string? ManagedIdentityClientId { get; set; }

    [JsonIgnore] public string Mode { get; set; } = "demo";
    [JsonIgnore] public string DbPath { get; set; } = "instance/demo.sqlite";
    [JsonIgnore] public string DbProvider { get; set; } = "sqlite";
    [JsonIgnore] public string? DbConnectionString { get; set; }
    [JsonIgnore] public bool DbUseManagedIdentity { get; set; }
    [JsonIgnore] public bool AllowContainerDemo { get; set; }

    public Dictionary<string, string> GetTaxonomy(string field) => field switch
    {
        "classification" => Classification,
        "criticality" => Criticality,
        _ => throw new ArgumentException($"Unknown taxonomy field: {field}", nameof(field))
    };

    public IReadOnlyList<string> AllConfiguredActors() =>
        [.. Operators, .. Teams.Values.SelectMany(t => t.Members)];
}

public static partial class SettingsLoader
{
    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,128}$")]
    private static partial Regex TaxonomyKeyRegex();

    private static bool EnvFlag(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1";
    }

    public static CanopyConfig Load(string? modeOverride = null, string? configPathOverride = null, string? dbPathOverride = null)
    {
        var mode = (modeOverride ?? Environment.GetEnvironmentVariable("CANOPY_MODE") ?? "demo").Trim();
        if (mode is not ("demo" or "azure")) throw new ArgumentException("CANOPY_MODE must be demo or azure");

        var path = configPathOverride ?? Environment.GetEnvironmentVariable("CANOPY_CONFIG");
        if (string.IsNullOrWhiteSpace(path))
        {
            if (mode == "azure") throw new ArgumentException("Azure mode requires CANOPY_CONFIG");
            path = ResolveDefaultDemoConfigPath();
        }

        var cfg = JsonSerializer.Deserialize<CanopyConfig>(File.ReadAllText(path))
            ?? throw new ArgumentException("Configuration JSON could not be parsed");

        cfg.Mode = mode;
        cfg.DbPath = !string.IsNullOrWhiteSpace(dbPathOverride) ? dbPathOverride
            : Environment.GetEnvironmentVariable("CANOPY_DB") is { Length: > 0 } envDb ? envDb
            : Path.Combine("instance", $"{mode}.sqlite");
        var prov = Environment.GetEnvironmentVariable("CANOPY_DB_PROVIDER");
        cfg.DbProvider = string.IsNullOrWhiteSpace(prov) ? "sqlite" : prov.Trim().ToLowerInvariant();
        var conn = Environment.GetEnvironmentVariable("CANOPY_DB_CONNECTION_STRING");
        cfg.DbConnectionString = string.IsNullOrWhiteSpace(conn) ? null : conn;
        cfg.DbUseManagedIdentity = EnvFlag("CANOPY_DB_USE_MANAGED_IDENTITY");
        cfg.AllowContainerDemo = EnvFlag("CANOPY_ALLOW_CONTAINER_DEMO");

        Validate(cfg);
        return cfg;
    }

    public static void Validate(CanopyConfig cfg)
    {
        if (cfg.Mode is not ("demo" or "azure")) throw new ArgumentException("CANOPY_MODE must be demo or azure");

        cfg.DbProvider = string.IsNullOrWhiteSpace(cfg.DbProvider) ? "sqlite" : cfg.DbProvider.Trim().ToLowerInvariant();
        if (cfg.DbProvider is not ("sqlite" or "postgres")) throw new ArgumentException("CANOPY_DB_PROVIDER must be sqlite or postgres");

        var hasOpGroup = !string.IsNullOrWhiteSpace(cfg.OperatorGroupId);
        if (!string.IsNullOrEmpty(cfg.OperatorGroupId))
        {
            if (!Guid.TryParse(cfg.OperatorGroupId, out var g)) throw new ArgumentException($"Invalid operator_group_id GUID: {cfg.OperatorGroupId}");
            cfg.OperatorGroupId = g.ToString("D").ToLowerInvariant();
        }

        if (cfg.Subscriptions.Count == 0 || (cfg.Operators.Count == 0 && !hasOpGroup) || cfg.Teams.Count == 0)
            throw new ArgumentException("Configure subscriptions, operators and teams");

        foreach (var (teamKey, team) in cfg.Teams)
        {
            if (team is null) throw new ArgumentException($"Invalid team configuration: {teamKey}");
            var hasGroup = !string.IsNullOrWhiteSpace(team.EntraGroupId);
            if (!string.IsNullOrEmpty(team.EntraGroupId))
            {
                if (!Guid.TryParse(team.EntraGroupId, out var g))
                    throw new ArgumentException($"Invalid entra_group_id GUID for team '{teamKey}': {team.EntraGroupId}");
                team.EntraGroupId = g.ToString("D").ToLowerInvariant();
            }
            if (team.Members.Count == 0 && !hasGroup)
                throw new ArgumentException($"Team '{teamKey}' must configure at least one member or an entra_group_id");
        }

        cfg.Subscriptions = cfg.Subscriptions.Select(sub => Guid.TryParse(sub, out var g)
            ? g.ToString("D").ToLowerInvariant()
            : throw new ArgumentException($"Invalid subscription GUID: {sub}")).ToList();

        if (cfg.TagKeys is null || cfg.TagKeys.Values().Any(string.IsNullOrWhiteSpace)
            || cfg.TagKeys.Values().Select(v => v.ToLowerInvariant()).Distinct().Count() != 3)
            throw new ArgumentException("Configure three distinct governed tag keys");

        foreach (var key in cfg.TagKeys.Values().Concat(cfg.Teams.Keys).Concat(cfg.Classification.Keys).Concat(cfg.Criticality.Keys))
            if (!TaxonomyKeyRegex().IsMatch(key)) throw new ArgumentException("Invalid taxonomy key");

        if (cfg.Classification.ContainsKey("unknown") || cfg.Criticality.ContainsKey("unknown") || cfg.ReviewDays is < 1 or > 730)
            throw new ArgumentException("Invalid review interval or reserved taxonomy value");
        if (cfg.ReminderDays is < 1 || (cfg.ReminderDays.HasValue && cfg.ReminderDays.Value > cfg.ReviewDays))
            throw new ArgumentException("reminder_days must be between 1 and review_days");
        if (cfg.EscalationDays is < 1 or > 365)
            throw new ArgumentException("escalation_days must be between 1 and 365");
        if (cfg.EscalationWorkflowEnv is not null && !TaxonomyKeyRegex().IsMatch(cfg.EscalationWorkflowEnv))
            throw new ArgumentException("Invalid escalation_workflow_env");

        if (cfg.Mode == "azure")
        {
            if (string.IsNullOrWhiteSpace(cfg.TenantId) || !Guid.TryParse(cfg.TenantId, out _))
                throw new ArgumentException("Azure mode requires a valid tenant_id GUID");
            foreach (var person in cfg.AllConfiguredActors())
                if (!Guid.TryParse(person, out _))
                    throw new ArgumentException($"Azure mode requires GUID object IDs for operators and team members: {person}");
        }
    }

    private static string ResolveDefaultDemoConfigPath()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "demo.json");
        if (File.Exists(baseDir)) return baseDir;
        var cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "demo.json");
        return File.Exists(cwdPath) ? cwdPath : throw new FileNotFoundException("Could not locate demo.json", baseDir);
    }
}
