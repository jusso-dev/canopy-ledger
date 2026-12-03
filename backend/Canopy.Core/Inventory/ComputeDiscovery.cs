using System.Text.Json;

namespace Canopy.Core.Inventory;

public static class ComputeDiscovery
{
    public const string Provenance = "Resource Graph (compute)";
    private static string P(string pascal) => $"coalesce(properties.{pascal}, properties.{char.ToLowerInvariant(pascal[0])}{pascal[1..]})";

    public const string SitesQuery =
        "Resources | where type =~ 'microsoft.web/sites' | project id=tolower(id), name, kind=tostring(kind), " +
        "httpsOnly=properties.httpsOnly, publicNetworkAccess=tostring(properties.publicNetworkAccess), " +
        "privateEndpointCount=array_length(properties.privateEndpointConnections), serverFarmId=tostring(properties.serverFarmId), " +
        "vnetSubnetId=tostring(properties.virtualNetworkSubnetId), defaultHostName=tolower(tostring(properties.defaultHostName)), " +
        "identityType=tostring(identity.type), flexRuntimeName=tostring(properties.functionAppConfig.runtime.name), " +
        "flexRuntimeVersion=tostring(properties.functionAppConfig.runtime.version) | order by id asc";

    public static readonly string SiteConfigQuery =
        "AppServiceResources | where type =~ 'microsoft.web/sites/config' | extend siteId=tolower(substring(id, 0, indexof(tolower(id), '/config/'))) | project siteId, " +
        $"linuxFx=tostring({P("LinuxFxVersion")}), windowsFx=tostring({P("WindowsFxVersion")}), netFramework=tostring({P("NetFrameworkVersion")}), " +
        $"php=tostring({P("PhpVersion")}), python=tostring({P("PythonVersion")}), node=tostring({P("NodeVersion")}), java=tostring({P("JavaVersion")}), " +
        $"powerShell=tostring({P("PowerShellVersion")}), minTls=tostring({P("MinTlsVersion")}), ftps=tostring({P("FtpsState")}), " +
        $"ipDefault=tostring({P("IpSecurityRestrictionsDefaultAction")}), ipRules={P("IpSecurityRestrictions")} | order by siteId asc";

    public const string ContainerAppsQuery =
        "Resources | where type =~ 'microsoft.app/containerapps' | project id=tolower(id), name, ingress=properties.configuration.ingress, containers=properties.template.containers, identityType=tostring(identity.type) | order by id asc";

    public const string AksQuery =
        "Resources | where type =~ 'microsoft.containerservice/managedclusters' | project id=tolower(id), name, kubernetesVersion=tostring(coalesce(properties.currentKubernetesVersion, properties.kubernetesVersion)), privateCluster=properties.apiServerAccessProfile.enablePrivateCluster, authorizedIpRanges=array_length(properties.apiServerAccessProfile.authorizedIPRanges), identityType=tostring(identity.type) | order by id asc";

    public const string VirtualMachinesQuery =
        "Resources | where type =~ 'microsoft.compute/virtualmachines' or type =~ 'microsoft.compute/virtualmachinescalesets' | extend storage=coalesce(properties.storageProfile, properties.virtualMachineProfile.storageProfile) | project id=tolower(id), name, type=tolower(type), publisher=tostring(storage.imageReference.publisher), offer=tostring(storage.imageReference.offer), sku=tostring(storage.imageReference.sku), osType=tostring(storage.osDisk.osType), identityType=tostring(identity.type) | order by id asc";

    public const string PublicIpAttachmentsQuery =
        "Resources | where type =~ 'microsoft.network/networkinterfaces' | mv-expand ipc=properties.ipConfigurations | where isnotempty(tostring(ipc.properties.publicIPAddress.id)) | project vmId=tolower(tostring(properties.virtualMachine.id)) | where isnotempty(vmId) | distinct vmId | order by vmId asc";

    public const string GatewayBackendsQuery =
        "Resources | where type =~ 'microsoft.network/applicationgateways' | extend waf=isnotempty(tostring(properties.firewallPolicy.id)) or isnotnull(properties.webApplicationFirewallConfiguration) | mv-expand pool=properties.backendAddressPools | mv-expand addr=pool.properties.backendAddresses | project gateway=name, gatewayKind='Application Gateway', waf, backend=tolower(tostring(addr.fqdn)) | where isnotempty(backend) | union (Resources | where type =~ 'microsoft.cdn/profiles/origingroups/origins' | project gateway=tostring(split(id, '/')[8]), gatewayKind='Front Door', waf=false, backend=tolower(tostring(properties.hostName))) | order by backend asc, gateway asc";

    public static readonly string[] AllQueries =
        [SitesQuery, SiteConfigQuery, ContainerAppsQuery, AksQuery, VirtualMachinesQuery, PublicIpAttachmentsQuery, GatewayBackendsQuery];

    public sealed record Gateway(string Name, string Kind, bool Waf);
    internal sealed record IpRuleAnalysis(int AllowCount, bool AllowsAll, bool OnlyGatewaySources);

    public static Dictionary<string, ComputeProfile> Build(
        IReadOnlyList<JsonElement> sites, IReadOnlyList<JsonElement> siteConfigs, IReadOnlyList<JsonElement> containerApps,
        IReadOnlyList<JsonElement> aks, IReadOnlyList<JsonElement> vms, IReadOnlyList<JsonElement> publicIpAttachments,
        IReadOnlyList<JsonElement> gatewayBackends)
    {
        var result = new Dictionary<string, ComputeProfile>(StringComparer.Ordinal);
        var gateways = new Dictionary<string, List<Gateway>>(StringComparer.Ordinal);
        foreach (var row in gatewayBackends)
        {
            var (backend, name) = (Str(row, "backend")?.ToLowerInvariant(), Str(row, "gateway"));
            if (string.IsNullOrEmpty(backend) || string.IsNullOrEmpty(name)) continue;
            if (!gateways.TryGetValue(backend, out var list)) gateways[backend] = list = [];
            var gw = new Gateway(name, Str(row, "gatewayKind") ?? "Gateway", Bool(row, "waf") == true);
            if (!list.Contains(gw)) list.Add(gw);
        }

        var configs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in siteConfigs) if (Str(row, "siteId")?.ToLowerInvariant() is { Length: > 0 } sid) configs[sid] = row;

        foreach (var site in sites)
            if (Str(site, "id")?.ToLowerInvariant() is { Length: > 0 } id)
                result[id] = BuildSite(site, configs.TryGetValue(id, out var cfg) && cfg.ValueKind == JsonValueKind.Object ? cfg : null, gateways);
        foreach (var app in containerApps) if (Str(app, "id")?.ToLowerInvariant() is { Length: > 0 } id) result[id] = BuildContainerApp(app, gateways);
        foreach (var cluster in aks) if (Str(cluster, "id")?.ToLowerInvariant() is { Length: > 0 } id) result[id] = BuildAks(cluster);

        var publicVms = publicIpAttachments.Select(r => Str(r, "vmId")?.ToLowerInvariant()).Where(v => !string.IsNullOrEmpty(v)).ToHashSet(StringComparer.Ordinal);
        foreach (var vm in vms) if (Str(vm, "id")?.ToLowerInvariant() is { Length: > 0 } id) result[id] = BuildVm(vm, publicVms.Contains(id));
        return result;
    }

    internal static ComputeProfile BuildSite(JsonElement site, JsonElement? cfg, IReadOnlyDictionary<string, List<Gateway>> gateways)
    {
        var name = Str(site, "name") ?? "app";
        var kind = (Str(site, "kind") ?? string.Empty).ToLowerInvariant();
        bool isFn = kind.Contains("functionapp", StringComparison.Ordinal), isLogic = kind.Contains("workflowapp", StringComparison.Ordinal),
            isLinux = kind.Contains("linux", StringComparison.Ordinal), isContainer = kind.Contains("container", StringComparison.Ordinal);

        var profile = new ComputeProfile
        {
            HostingKind = isLogic ? "Logic App (Standard)" : isFn ? "Function App" : "App Service",
            Os = isLinux ? "Linux" : "Windows", Plan = LastSegment(Str(site, "serverFarmId")),
            Identity = NullIfNone(Str(site, "identityType")), Provenance = [Provenance]
        };

        if (RuntimeParser.ParseFlexRuntime(Str(site, "flexRuntimeName"), Str(site, "flexRuntimeVersion")) is { } flex) profile.Runtimes.Add(flex);

        if (cfg is { } c)
        {
            if (profile.Runtimes.Count == 0)
            {
                var (rts, image) = RuntimeParser.ParseFxVersion(isLinux ? Str(c, "linuxFx") : Str(c, "windowsFx"));
                if (rts.Count == 0 && image is null) (rts, image) = RuntimeParser.ParseFxVersion(Str(c, "linuxFx") ?? Str(c, "windowsFx"));
                profile.Runtimes.AddRange(rts);
                if (image is not null) { profile.Images.Add(image); isContainer = true; }
            }
            if (profile.Runtimes.Count == 0 && !isLinux && !isContainer)
                profile.Runtimes.AddRange(RuntimeParser.ParseWindowsSiteConfig(Str(c, "netFramework"), Str(c, "php"), Str(c, "python"), Str(c, "node"), Str(c, "java"), Str(c, "powerShell"), isFn));
            profile.Network.MinTlsVersion = Str(c, "minTls");
            profile.Network.FtpsState = Str(c, "ftps");
        }

        profile.Network.HttpsOnly = Bool(site, "httpsOnly");
        profile.Network.VnetSubnetId = Str(site, "vnetSubnetId");
        var host = Str(site, "defaultHostName")?.ToLowerInvariant();
        var siteGateways = host is not null && gateways.TryGetValue(host, out var gws) ? gws : [];
        profile.Network.IngressGateways = siteGateways.Select(g => g.Name).ToList();

        var peCount = Int(site, "privateEndpointCount") ?? 0;
        var rules = cfg is { } c2 ? AnalyzeIpRules(c2) : null;
        var exposure = string.Equals(Str(site, "publicNetworkAccess"), "Disabled", StringComparison.OrdinalIgnoreCase) ? NetworkProfile.ExposurePrivate
            : rules is null ? NetworkProfile.ExposureUnknown
            : rules.AllowsAll ? NetworkProfile.ExposureInternetDirect
            : (rules.OnlyGatewaySources || (siteGateways.Count > 0 && rules.AllowCount > 0)) ? NetworkProfile.ExposureViaGateway
            : rules.AllowCount > 0 ? NetworkProfile.ExposureInternetRestricted : NetworkProfile.ExposurePrivate;

        profile.Network.Exposure = exposure;
        profile.Network.IpRestrictionCount = rules?.AllowCount;
        profile.Network.AllowsAllIps = rules?.AllowsAll;

        var label = $"{name} ({profile.HostingKind})";
        if (exposure == NetworkProfile.ExposureInternetDirect) profile.Network.Paths.Add($"Internet → {label} · all source IPs allowed");
        else if (exposure == NetworkProfile.ExposureInternetRestricted) profile.Network.Paths.Add($"Internet → {label} · {rules!.AllowCount} access restriction rule(s)");
        foreach (var gw in siteGateways) profile.Network.Paths.Add($"Internet → {gw.Name} ({gw.Kind}{(gw.Waf ? ", WAF" : string.Empty)}) → {label}");
        if (rules?.OnlyGatewaySources == true && siteGateways.Count == 0) profile.Network.Paths.Add($"Internet → Azure Front Door / gateway (service tag) → {label}");
        if (peCount > 0) profile.Network.Paths.Add($"Private endpoint ({peCount}) → {label}");
        if (!string.IsNullOrEmpty(profile.Network.VnetSubnetId)) profile.Network.Paths.Add($"{label} → VNet subnet {LastSegment(profile.Network.VnetSubnetId)} (outbound integration)");
        return profile;
    }

    internal static ComputeProfile BuildContainerApp(JsonElement app, IReadOnlyDictionary<string, List<Gateway>> gateways)
    {
        var name = Str(app, "name") ?? "app";
        var profile = new ComputeProfile { HostingKind = "Container App", Os = "Linux", Identity = NullIfNone(Str(app, "identityType")), Provenance = [Provenance] };
        if (app.TryGetProperty("containers", out var containers) && containers.ValueKind == JsonValueKind.Array)
            foreach (var container in containers.EnumerateArray())
                if (Str(container, "image") is { Length: > 0 } image)
                {
                    profile.Images.Add(image);
                    foreach (var rt in RuntimeParser.InferFromImage(image))
                        if (!profile.Runtimes.Any(r => r.Key == rt.Key)) profile.Runtimes.Add(rt);
                }

        var label = $"{name} (Container App)";
        if (!app.TryGetProperty("ingress", out var ingress) || ingress.ValueKind != JsonValueKind.Object)
        { profile.Network.Exposure = NetworkProfile.ExposurePrivate; profile.Network.Paths.Add($"{label} · no ingress configured"); return profile; }

        profile.Network.HttpsOnly = Bool(ingress, "allowInsecure") is { } insecure ? !insecure : null;
        var fqdn = Str(ingress, "fqdn")?.ToLowerInvariant();
        var appGateways = fqdn is not null && gateways.TryGetValue(fqdn, out var gws) ? gws : [];
        profile.Network.IngressGateways = appGateways.Select(g => g.Name).ToList();

        if (Bool(ingress, "external") != true)
        { profile.Network.Exposure = NetworkProfile.ExposurePrivate; profile.Network.Paths.Add($"Container Apps environment VNet → {label} · internal ingress"); }
        else
        {
            var allowCount = ingress.TryGetProperty("ipSecurityRestrictions", out var r) && r.ValueKind == JsonValueKind.Array
                ? r.EnumerateArray().Count(x => string.Equals(Str(x, "action"), "Allow", StringComparison.OrdinalIgnoreCase)) : 0;
            profile.Network.IpRestrictionCount = allowCount;
            profile.Network.AllowsAllIps = allowCount == 0;
            profile.Network.Exposure = appGateways.Count > 0 && allowCount > 0 ? NetworkProfile.ExposureViaGateway
                : allowCount > 0 ? NetworkProfile.ExposureInternetRestricted : NetworkProfile.ExposureInternetDirect;
            if (allowCount == 0) profile.Network.Paths.Add($"Internet → {label} · external ingress, all source IPs allowed");
            else if (appGateways.Count == 0) profile.Network.Paths.Add($"Internet → {label} · {allowCount} IP allow rule(s)");
        }
        foreach (var gw in appGateways) profile.Network.Paths.Add($"Internet → {gw.Name} ({gw.Kind}{(gw.Waf ? ", WAF" : string.Empty)}) → {label}");
        return profile;
    }

    internal static ComputeProfile BuildAks(JsonElement cluster)
    {
        var name = Str(cluster, "name") ?? "cluster";
        var profile = new ComputeProfile { HostingKind = "AKS cluster", Os = "Linux", Identity = NullIfNone(Str(cluster, "identityType")), Provenance = [Provenance] };
        var parts = RuntimeParser.NormalizeVersion(Str(cluster, "kubernetesVersion")).Split('.');
        if (parts.Length >= 2) profile.Runtimes.Add(new RuntimeRef { Stack = "kubernetes", Version = $"{parts[0]}.{parts[1]}", Raw = Str(cluster, "kubernetesVersion") ?? $"{parts[0]}.{parts[1]}" });

        var label = $"{name} API server";
        if (Bool(cluster, "privateCluster") == true) { profile.Network.Exposure = NetworkProfile.ExposurePrivate; profile.Network.Paths.Add($"VNet → {label} · private cluster"); }
        else if ((Int(cluster, "authorizedIpRanges") ?? 0) > 0)
        {
            profile.Network.Exposure = NetworkProfile.ExposureInternetRestricted;
            profile.Network.IpRestrictionCount = Int(cluster, "authorizedIpRanges");
            profile.Network.AllowsAllIps = false;
            profile.Network.Paths.Add($"Internet → {label} · {profile.Network.IpRestrictionCount} authorised IP range(s)");
        }
        else { profile.Network.Exposure = NetworkProfile.ExposureInternetDirect; profile.Network.AllowsAllIps = true; profile.Network.Paths.Add($"Internet → {label} · no authorised IP ranges"); }
        return profile;
    }

    internal static ComputeProfile BuildVm(JsonElement vm, bool hasPublicIp)
    {
        var name = Str(vm, "name") ?? "vm";
        var isScaleSet = (Str(vm, "type") ?? string.Empty).Contains("scalesets", StringComparison.Ordinal);
        var profile = new ComputeProfile { HostingKind = isScaleSet ? "VM scale set" : "Virtual machine", Os = Str(vm, "osType"), Identity = NullIfNone(Str(vm, "identityType")), Provenance = [Provenance] };
        if (RuntimeParser.ParseVmImage(Str(vm, "publisher"), Str(vm, "offer"), Str(vm, "sku")) is { } os) profile.Runtimes.Add(os);
        if (isScaleSet) profile.Network.Exposure = NetworkProfile.ExposureUnknown;
        else
        {
            profile.Network.PublicIp = hasPublicIp;
            profile.Network.Exposure = hasPublicIp ? NetworkProfile.ExposureInternetDirect : NetworkProfile.ExposurePrivate;
            if (hasPublicIp) profile.Network.Paths.Add($"Internet → public IP → {name} (Virtual machine) · NSG rules not evaluated");
        }
        return profile;
    }

    internal static IpRuleAnalysis AnalyzeIpRules(JsonElement cfg)
    {
        var defaultAction = Str(cfg, "ipDefault");
        var allows = new List<JsonElement>();
        bool allowAny = false, denyAny = false;

        if (cfg.TryGetProperty("ipRules", out var rules) && rules.ValueKind == JsonValueKind.Array)
        {
            foreach (var rule in rules.EnumerateArray())
            {
                var action = Str(rule, "action");
                var ip = Str(rule, "ipAddress");
                var isWildcard = IsWildcardIp(ip) || (ip is null && Str(rule, "vnetSubnetResourceId") is null && Str(rule, "tag") is null);
                if (string.Equals(action, "Deny", StringComparison.OrdinalIgnoreCase)) { if (isWildcard) denyAny = true; continue; }
                if (!string.Equals(action, "Allow", StringComparison.OrdinalIgnoreCase)) continue;
                if (isWildcard) { allowAny = true; continue; }
                allows.Add(rule);
            }
        }

        var allowsAll = allowAny || string.Equals(defaultAction, "Allow", StringComparison.OrdinalIgnoreCase)
            || (allows.Count == 0 && !string.Equals(defaultAction, "Deny", StringComparison.OrdinalIgnoreCase) && !denyAny);
        var onlyGateway = allows.Count > 0 && allows.All(r =>
            (string.Equals(Str(r, "tag"), "ServiceTag", StringComparison.OrdinalIgnoreCase)
             && (Str(r, "ipAddress") ?? string.Empty).StartsWith("AzureFrontDoor", StringComparison.OrdinalIgnoreCase))
            || Str(r, "vnetSubnetResourceId") is not null);
        return new IpRuleAnalysis(allows.Count, allowsAll, onlyGateway && !allowsAll);
    }

    private static bool IsWildcardIp(string? ip) => ip is not null && (ip.Equals("Any", StringComparison.OrdinalIgnoreCase) || ip is "0.0.0.0/0" or "::/0");
    private static string? Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()!.Trim() : null;
    private static bool? Bool(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v)
        ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.String when bool.TryParse(v.GetString(), out var b) => b, _ => null } : null;
    private static int? Int(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    private static string? LastSegment(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.TrimEnd('/').Split('/')[^1];
    private static string? NullIfNone(string? id) => string.IsNullOrWhiteSpace(id) || id.Equals("None", StringComparison.OrdinalIgnoreCase) ? null : id;
}
