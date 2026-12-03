using System.Runtime.CompilerServices;
using System.Text.Json;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;

namespace Canopy.Core.Cloud;

public sealed class DemoCloudAdapter : ICloudAdapter
{
    private readonly ILedgerRepository _repository;
    private readonly CanopyConfig _cfg;

    public DemoCloudAdapter(LedgerDatabase database, CanopyConfig cfg)
        : this(new SqliteLedgerRepository(database), cfg)
    {
    }

    public DemoCloudAdapter(ILedgerRepository repository, CanopyConfig cfg)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var sub = _cfg.Subscriptions[0];
        var rows = new (
            string Group,
            string Kind,
            string Name,
            string Team,
            string Network,
            int? PrivateEndpointCount,
            string NetworkAclDefaultAction,
            int? DefenderRecommendations,
            string[] Provenance)[]
        {
            (
                "Payroll",
                "Microsoft.Web/sites",
                "payroll-web",
                "finance",
                "Enabled",
                0,
                "Not applicable",
                1,
                [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud]
            ),
            (
                "Payroll",
                "Microsoft.Storage/storageAccounts",
                "payrolldocs",
                "finance",
                "Disabled",
                1,
                "Deny",
                0,
                [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud]
            ),
            (
                "Payroll",
                "Microsoft.Sql/servers",
                "shared-sql",
                "",
                "",
                null,
                "Unknown",
                null,
                [PostureDetails.SourceResourceGraph]
            ),
            (
                "Reporting",
                "Microsoft.Web/sites",
                "report-api",
                "finance",
                "Enabled",
                0,
                "Not applicable",
                2,
                [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud]
            ),
            (
                "Reporting",
                "Microsoft.Storage/storageAccounts",
                "reportarchive",
                "platform",
                "Disabled",
                2,
                "Deny",
                0,
                [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud]
            ),
            (
                "Archive",
                "Microsoft.Storage/storageAccounts",
                "oldarchive",
                "",
                "",
                null,
                "Allow",
                null,
                [PostureDetails.SourceResourceGraph]
            )
        };

        var keys = _cfg.TagKeys;

        foreach (var (group, kind, name, team, network, privateEndpoints, aclDefaultAction, defenderRecs, provenance) in rows)
        {
            ct.ThrowIfCancellationRequested();
            var rid = $"/subscriptions/{sub}/resourceGroups/{group}/providers/{kind}/{name}";
            var ridLower = rid.ToLowerInvariant();

            var tags = new Dictionary<string, string>
            {
                ["workload"] = group,
                ["costCentre"] = "operations"
            };

            if (!string.IsNullOrEmpty(team))
            {
                tags[keys.Owner] = team;
                tags[keys.Classification] = "confidential";
                tags[keys.Criticality] = "high";
            }

            _repository.UpsertDemoTagsIfMissing(ridLower, CanonicalJson.Dump(tags));

            var currentTags = ReadTags(ridLower);
            yield return new CloudResource
            {
                Id = rid,
                Name = name,
                Type = kind,
                ResourceGroup = group,
                SubscriptionId = sub,
                Tags = currentTags,
                PublicNetworkAccess = network,
                PrivateEndpointCount = privateEndpoints,
                NetworkAclDefaultAction = aclDefaultAction,
                DefenderRecommendations = defenderRecs,
                PostureProvenance = provenance.ToList(),
                Compute = DemoCompute(name)
            };
        }

        await Task.CompletedTask;
    }

    /// <summary>Synthetic compute catalogue for the local demo: one end-of-life internet-facing app, one behind a WAF.</summary>
    internal static ComputeProfile? DemoCompute(string name) => name switch
    {
        "payroll-web" => new ComputeProfile
        {
            HostingKind = "App Service",
            Os = "Linux",
            Plan = "asp-payroll",
            Identity = "SystemAssigned",
            Runtimes = [new RuntimeRef { Stack = "dotnet", Version = "6.0", Raw = "DOTNETCORE|6.0" }],
            Network = new NetworkProfile
            {
                Exposure = NetworkProfile.ExposureInternetDirect,
                HttpsOnly = true,
                MinTlsVersion = "1.2",
                FtpsState = "FtpsOnly",
                IpRestrictionCount = 0,
                AllowsAllIps = true,
                Paths =
                [
                    "Internet → payroll-web (App Service) · all source IPs allowed",
                    "payroll-web (App Service) → VNet subnet snet-payroll-apps (outbound integration)"
                ],
                VnetSubnetId = "snet-payroll-apps"
            },
            Provenance = [ComputeDiscovery.Provenance]
        },
        "report-api" => new ComputeProfile
        {
            HostingKind = "Function App",
            Os = "Linux",
            Plan = "flex-reporting",
            Identity = "UserAssigned",
            Runtimes = [new RuntimeRef { Stack = "nodejs", Version = "20", Raw = "node|20" }],
            Network = new NetworkProfile
            {
                Exposure = NetworkProfile.ExposureViaGateway,
                HttpsOnly = true,
                MinTlsVersion = "1.2",
                FtpsState = "Disabled",
                IpRestrictionCount = 1,
                AllowsAllIps = false,
                IngressGateways = ["agw-reporting"],
                Paths = ["Internet → agw-reporting (Application Gateway, WAF) → report-api (Function App)"]
            },
            Provenance = [ComputeDiscovery.Provenance]
        },
        _ => null
    };

    public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ReadTags(resourceId.ToLowerInvariant()));
    }

    public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var ridLower = resourceId.ToLowerInvariant();
        var current = ReadTags(ridLower);
        var merged = TagHelpers.MergeTags(current, changes);
        _repository.UpdateDemoTags(ridLower, CanonicalJson.Dump(merged));
        return Task.CompletedTask;
    }

    private Dictionary<string, string> ReadTags(string ridLower)
    {
        var json = _repository.GetDemoTags(ridLower);
        if (json is null)
        {
            throw new KeyNotFoundException($"Demo resource tags not found: {ridLower}");
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
    }
}
