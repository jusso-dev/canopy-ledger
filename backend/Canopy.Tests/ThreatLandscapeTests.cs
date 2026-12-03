using System.Net;
using System.Text;
using System.Text.Json;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;
using Canopy.Core.ThreatIntel;
using Xunit;

namespace Canopy.Tests;

public sealed class ThreatLandscapeTests : IDisposable
{
    private const string Sub = "11111111-1111-4111-8111-111111111111";
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;

    public ThreatLandscapeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-threat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    // ---------- Runtime parsing ----------

    [Theory]
    [InlineData("DOTNETCORE|8.0", "dotnet", "8.0")]
    [InlineData("DOTNET-ISOLATED|9.0", "dotnet", "9.0")]
    [InlineData("NODE|20-lts", "nodejs", "20")]
    [InlineData("PYTHON|3.11", "python", "3.11")]
    [InlineData("PHP|8.2", "php", "8.2")]
    [InlineData("JAVA|17-java17", "java", "17")]
    [InlineData("TOMCAT|10.1-java21", "java", "21")]
    [InlineData("JAVA|8-jre8", "java", "8")]
    [InlineData("PowerShell|7.4", "powershell", "7.4")]
    public void ParseFxVersion_Maps_Stacks(string fx, string stack, string version)
    {
        var (runtimes, image) = RuntimeParser.ParseFxVersion(fx);
        var rt = Assert.Single(runtimes);
        Assert.Equal(stack, rt.Stack);
        Assert.Equal(version, rt.Version);
        Assert.Equal(fx, rt.Raw);
        Assert.Null(image);
    }

    [Fact]
    public void ParseFxVersion_Docker_Returns_Image_And_Infers_Runtime()
    {
        var (runtimes, image) = RuntimeParser.ParseFxVersion("DOCKER|mcr.microsoft.com/dotnet/aspnet:8.0.11-bookworm-slim");
        Assert.Equal("mcr.microsoft.com/dotnet/aspnet:8.0.11-bookworm-slim", image);
        var rt = Assert.Single(runtimes);
        Assert.Equal("dotnet", rt.Stack);
        Assert.Equal("8.0.11", rt.Version);

        Assert.Empty(RuntimeParser.ParseFxVersion("").Runtimes);
        Assert.Empty(RuntimeParser.ParseFxVersion("garbage").Runtimes);
        Assert.Empty(RuntimeParser.ParseFxVersion("DOCKER|myregistry.azurecr.io/app:latest").Runtimes);
    }

    [Theory]
    [InlineData("node:20.11.1-alpine", "nodejs", "20.11.1")]
    [InlineData("docker.io/library/python:3.12-slim", "python", "3.12")]
    [InlineData("mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated8.0", "dotnet", "8.0")]
    [InlineData("mcr.microsoft.com/azure-functions/node:4-node20", "nodejs", "20")]
    [InlineData("eclipse-temurin:21-jre", "java", "21")]
    [InlineData("php:8.1-fpm@sha256:abcd", "php", "8.1")]
    public void InferFromImage_Recognises_Official_Images(string image, string stack, string version)
    {
        var rt = Assert.Single(RuntimeParser.InferFromImage(image));
        Assert.Equal(stack, rt.Stack);
        Assert.Equal(version, rt.Version);
    }

    [Fact]
    public void InferFromImage_Ignores_Custom_Or_Untagged_Images()
    {
        Assert.Empty(RuntimeParser.InferFromImage("contoso.azurecr.io/payroll/api:2026.11.3"));
        Assert.Empty(RuntimeParser.InferFromImage("node"));
        Assert.Empty(RuntimeParser.InferFromImage(null));
    }

    [Fact]
    public void Windows_SiteConfig_Reports_Configured_Stack_Not_Default_Clr()
    {
        var node = RuntimeParser.ParseWindowsSiteConfig("v4.0", null, null, "~18", null, null, isFunctionApp: false);
        Assert.Equal(["nodejs@18"], node.Select(r => r.Key));

        var net = RuntimeParser.ParseWindowsSiteConfig("v8.0", null, null, null, null, null, isFunctionApp: true);
        Assert.Equal(["dotnet@8.0"], net.Select(r => r.Key));

        var classic = RuntimeParser.ParseWindowsSiteConfig("v4.0", null, null, null, null, null, isFunctionApp: false);
        Assert.Equal(["dotnetfx@4.8"], classic.Select(r => r.Key));

        Assert.Empty(RuntimeParser.ParseWindowsSiteConfig("v4.0", "Off", null, null, null, null, isFunctionApp: true));
    }

    [Theory]
    [InlineData("Canonical", "0001-com-ubuntu-server-jammy", "22_04-lts-gen2", "ubuntu", "22.04")]
    [InlineData("Canonical", "ubuntu-24_04-lts", "server", "ubuntu", "24.04")]
    [InlineData("Canonical", "0001-com-ubuntu-server-focal", "gen2", "ubuntu", "20.04")]
    [InlineData("MicrosoftWindowsServer", "WindowsServer", "2019-datacenter-gensecond", "windows-server", "2019")]
    public void ParseVmImage_Maps_Os(string publisher, string offer, string sku, string stack, string version)
    {
        var rt = RuntimeParser.ParseVmImage(publisher, offer, sku);
        Assert.NotNull(rt);
        Assert.Equal(stack, rt.Stack);
        Assert.Equal(version, rt.Version);
    }

    // ---------- Lifecycle ----------

    [Fact]
    public void Lifecycle_Snapshot_Classifies_Eol_EndingSoon_And_Supported()
    {
        var catalog = LifecycleCatalog.LoadBundled();
        Assert.False(string.IsNullOrEmpty(catalog.AsOf));

        Assert.Equal(LifecycleStatus.EndOfLife, catalog.Evaluate("dotnet", "6.0", Now).Status);
        Assert.Equal("6", catalog.Evaluate("dotnet", "6.0", Now).Cycle);
        Assert.Equal(LifecycleStatus.EndOfLife, catalog.Evaluate("nodejs", "18", Now).Status);
        Assert.Equal(LifecycleStatus.EndOfLife, catalog.Evaluate("python", "3.8", Now).Status);
        Assert.Equal(LifecycleStatus.Supported, catalog.Evaluate("python", "3.12", Now).Status);
        Assert.Equal(LifecycleStatus.Supported, catalog.Evaluate("dotnet", "10.0.3", Now).Status);
        Assert.Equal(LifecycleStatus.Unknown, catalog.Evaluate("cobol", "85", Now).Status);

        // Python 3.11 ends 2027-10-31: "Ending soon" once inside the 180-day window.
        Assert.Equal(LifecycleStatus.EndingSoon, catalog.Evaluate("python", "3.11", new DateTimeOffset(2027, 7, 1, 0, 0, 0, TimeSpan.Zero)).Status);

        // Longest dotted-prefix match: 3.1 must not match 3.10 / 3.11.
        Assert.Equal("3.10", catalog.FindCycle("python", "3.10")!.Name);
        Assert.Equal("4.8.1", catalog.FindCycle("dotnetfx", "4.8.1")!.Name);
    }

    // ---------- Compute discovery ----------

    private static List<JsonElement> Rows(params object[] rows) =>
        rows.Select(r => JsonSerializer.SerializeToElement(r)).ToList();

    [Fact]
    public void ComputeDiscovery_Builds_Runtimes_Exposure_And_Paths()
    {
        var web = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Web/sites/payroll-web";
        var fn = $"/subscriptions/{Sub}/resourceGroups/Reporting/providers/Microsoft.Web/sites/report-fn";
        var priv = $"/subscriptions/{Sub}/resourceGroups/Hr/providers/Microsoft.Web/sites/hr-internal";
        var ca = $"/subscriptions/{Sub}/resourceGroups/Apps/providers/Microsoft.App/containerApps/orders";
        var aks = $"/subscriptions/{Sub}/resourceGroups/Apps/providers/Microsoft.ContainerService/managedClusters/aks1";
        var vm = $"/subscriptions/{Sub}/resourceGroups/Legacy/providers/Microsoft.Compute/virtualMachines/jumpbox";

        var profiles = ComputeDiscovery.Build(
            sites: Rows(
                new { id = web.ToLowerInvariant(), name = "payroll-web", kind = "app,linux", httpsOnly = true, publicNetworkAccess = "", privateEndpointCount = 0, defaultHostName = "payroll-web.azurewebsites.net", vnetSubnetId = $"/subscriptions/{Sub}/resourceGroups/net/providers/Microsoft.Network/virtualNetworks/v/subnets/apps", identityType = "SystemAssigned" },
                new { id = fn.ToLowerInvariant(), name = "report-fn", kind = "functionapp,linux", httpsOnly = true, defaultHostName = "report-fn.azurewebsites.net", flexRuntimeName = "node", flexRuntimeVersion = "20" },
                new { id = priv.ToLowerInvariant(), name = "hr-internal", kind = "app", httpsOnly = false, publicNetworkAccess = "Disabled", privateEndpointCount = 1, defaultHostName = "hr-internal.azurewebsites.net" }),
            siteConfigs: Rows(
                new { siteId = web.ToLowerInvariant(), linuxFx = "DOTNETCORE|6.0", minTls = "1.2", ftps = "FtpsOnly", ipRules = new[] { new { action = "Allow", ipAddress = "Any", priority = 2147483647 } } },
                new { siteId = fn.ToLowerInvariant(), linuxFx = "", ipRules = new object[] { new { action = "Allow", tag = "ServiceTag", ipAddress = "AzureFrontDoor.Backend", priority = 100 }, new { action = "Deny", ipAddress = "Any", priority = 2147483647 } } },
                new { siteId = priv.ToLowerInvariant(), windowsFx = "", netFramework = "v4.0", node = "~18", ipRules = Array.Empty<object>() }),
            containerApps: Rows(
                new { id = ca.ToLowerInvariant(), name = "orders", ingress = new { external = true, fqdn = "orders.happyhill.australiaeast.azurecontainerapps.io", allowInsecure = false }, containers = new[] { new { image = "docker.io/library/python:3.9-slim" }, new { image = "contoso.azurecr.io/sidecar:1.2.3" } } }),
            aks: Rows(new { id = aks.ToLowerInvariant(), name = "aks1", kubernetesVersion = "1.29.7", privateCluster = false, authorizedIpRanges = 2 }),
            vms: Rows(new { id = vm.ToLowerInvariant(), name = "jumpbox", type = "microsoft.compute/virtualmachines", publisher = "Canonical", offer = "0001-com-ubuntu-server-focal", sku = "20_04-lts-gen2", osType = "Linux" }),
            publicIpAttachments: Rows(new { vmId = vm.ToLowerInvariant() }),
            gatewayBackends: Rows(new { gateway = "fd-orders", gatewayKind = "Front Door", waf = false, backend = "orders.happyhill.australiaeast.azurecontainerapps.io" }));

        var w = profiles[web.ToLowerInvariant()];
        Assert.Equal("App Service", w.HostingKind);
        Assert.Equal("Linux", w.Os);
        Assert.Equal(["dotnet@6.0"], w.Runtimes.Select(r => r.Key));
        Assert.Equal(NetworkProfile.ExposureInternetDirect, w.Network.Exposure);
        Assert.True(w.Network.AllowsAllIps);
        Assert.Contains(w.Network.Paths, p => p.StartsWith("Internet → payroll-web", StringComparison.Ordinal));
        Assert.Contains(w.Network.Paths, p => p.Contains("VNet subnet apps", StringComparison.Ordinal));

        var f = profiles[fn.ToLowerInvariant()];
        Assert.Equal("Function App", f.HostingKind);
        Assert.Equal(["nodejs@20"], f.Runtimes.Select(r => r.Key));
        Assert.Equal(NetworkProfile.ExposureViaGateway, f.Network.Exposure);
        Assert.False(f.Network.AllowsAllIps);

        var p = profiles[priv.ToLowerInvariant()];
        Assert.Equal(["nodejs@18"], p.Runtimes.Select(r => r.Key));
        Assert.Equal(NetworkProfile.ExposurePrivate, p.Network.Exposure);
        Assert.Contains(p.Network.Paths, x => x.StartsWith("Private endpoint (1)", StringComparison.Ordinal));

        var c = profiles[ca.ToLowerInvariant()];
        Assert.Equal("Container App", c.HostingKind);
        Assert.Equal(2, c.Images.Count);
        Assert.Equal(["python@3.9"], c.Runtimes.Select(r => r.Key));
        Assert.Equal(NetworkProfile.ExposureInternetDirect, c.Network.Exposure);
        Assert.Contains(c.Network.Paths, x => x.Contains("fd-orders (Front Door)", StringComparison.Ordinal));

        var k = profiles[aks.ToLowerInvariant()];
        Assert.Equal(["kubernetes@1.29"], k.Runtimes.Select(r => r.Key));
        Assert.Equal(NetworkProfile.ExposureInternetRestricted, k.Network.Exposure);

        var v = profiles[vm.ToLowerInvariant()];
        Assert.Equal(["ubuntu@20.04"], v.Runtimes.Select(r => r.Key));
        Assert.True(v.Network.PublicIp);
        Assert.Equal(NetworkProfile.ExposureInternetDirect, v.Network.Exposure);
    }

    [Fact]
    public void IpRules_Implicit_AllowAll_Deny_Default_And_Explicit_Ranges()
    {
        JsonElement Cfg(object o) => JsonSerializer.SerializeToElement(o);

        Assert.True(ComputeDiscovery.AnalyzeIpRules(Cfg(new { ipRules = Array.Empty<object>() })).AllowsAll);
        Assert.False(ComputeDiscovery.AnalyzeIpRules(Cfg(new { ipDefault = "Deny", ipRules = Array.Empty<object>() })).AllowsAll);

        var restricted = ComputeDiscovery.AnalyzeIpRules(Cfg(new { ipRules = new[] { new { action = "Allow", ipAddress = "203.0.113.0/24" } } }));
        Assert.False(restricted.AllowsAll);
        Assert.Equal(1, restricted.AllowCount);
        Assert.False(restricted.OnlyGatewaySources);

        var withAllowDefault = ComputeDiscovery.AnalyzeIpRules(Cfg(new { ipDefault = "Allow", ipRules = new[] { new { action = "Allow", ipAddress = "203.0.113.0/24" } } }));
        Assert.True(withAllowDefault.AllowsAll);
    }

    [Fact]
    public async Task AzureAdapter_Attaches_Compute_From_Catalogue_Queries_And_Degrades_On_Failure()
    {
        var webId = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Web/sites/payroll-web";
        var queries = new List<string>();

        HttpResponseMessage Respond(string query, bool failCompute)
        {
            queries.Add(query);
            if (query.StartsWith("Resources | project", StringComparison.Ordinal))
            {
                return Json(new { data = new[] { new { id = webId, name = "payroll-web", type = "Microsoft.Web/sites", resourceGroup = "Payroll", subscriptionId = Sub, tags = new Dictionary<string, string>() } } });
            }

            if (failCompute && query.StartsWith("AppServiceResources", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (query == ComputeDiscovery.SitesQuery)
            {
                return Json(new { data = new[] { new { id = webId.ToLowerInvariant(), name = "payroll-web", kind = "app,linux", httpsOnly = true } } });
            }

            if (query == ComputeDiscovery.SiteConfigQuery)
            {
                return Json(new { data = new[] { new { siteId = webId.ToLowerInvariant(), linuxFx = "NODE|18-lts" } } });
            }

            return Json(new { data = Array.Empty<object>() });
        }

        var cfg = CreateAzureConfig();
        var adapter = new AzureCloudAdapter(
            cfg,
            new HttpClient(new FakeHandler(body => Respond(Query(body), failCompute: false))),
            new FakeTokenProvider(),
            enableDefenderEnrichment: false,
            enableComputeDiscovery: true);

        var items = await Collect(adapter.InventoryAsync());
        var web = Assert.Single(items);
        Assert.NotNull(web.Compute);
        Assert.Equal(["nodejs@18"], web.Compute.Runtimes.Select(r => r.Key));
        foreach (var q in ComputeDiscovery.AllQueries)
        {
            Assert.Contains(q, queries);
        }

        // Catalogue queries are read-only Resource Graph calls: no ARM config/appsettings endpoints.
        Assert.DoesNotContain(queries, q => q.Contains("appsettings", StringComparison.OrdinalIgnoreCase));

        var degraded = new AzureCloudAdapter(
            cfg,
            new HttpClient(new FakeHandler(body => Respond(Query(body), failCompute: true))),
            new FakeTokenProvider(),
            enableDefenderEnrichment: false,
            enableComputeDiscovery: true);
        var degradedItems = await Collect(degraded.InventoryAsync());
        var degradedWeb = Assert.Single(degradedItems);
        Assert.Null(degradedWeb.Compute);
        Assert.True(degradedWeb.ComputeUnavailable);
    }

    [Fact]
    public async Task Transient_Compute_Discovery_Failure_Keeps_Stored_Profile_And_Confirmation()
    {
        var (_, _, ledger, cloud) = DemoEnv("carry-forward.sqlite");
        await ledger.ScanAsync(cloud);
        var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll");
        ledger.Decide(payroll.Id, "demo-reviewer", payroll.Revision, "confirm", "finance", "confidential", "high");

        var rows = await Collect(cloud.InventoryAsync());
        foreach (var r in rows)
        {
            r.Compute = null;
            r.ComputeUnavailable = true;
        }

        await ledger.ScanAsync(new StubCloud(rows));
        var after = ledger.GetWorkload(payroll.Id);
        Assert.Equal("Confirmed", after.Status);
        Assert.Equal("DOTNETCORE|6.0", after.Members.Single(m => m.Name == "payroll-web").Compute!.Runtimes[0].Raw);
    }

    [Fact]
    public void Feed_Urls_Must_Be_Https()
    {
        Assert.Equal("https://cve.now/CVE-1", CveNowFeed.SafeUrl("https://cve.now/CVE-1"));
        Assert.Null(CveNowFeed.SafeUrl("javascript:alert(1)"));
        Assert.Null(CveNowFeed.SafeUrl("http://cve.now/CVE-1"));
        Assert.Null(CveNowFeed.SafeUrl(null));
    }

    // ---------- cve.now client ----------

    [Fact]
    public async Task CveNow_Dotnet_Uses_Check_With_Runtime_Packages_And_Dedupes()
    {
        string? path = null;
        string? body = null;
        var feed = new CveNowFeed(new HttpClient(new FakeHandler((req, b) =>
        {
            path = req.RequestUri!.PathAndQuery;
            body = b;
            return Json(new
            {
                affected = new object[]
                {
                    new { id = "CVE-2025-1", title = "RCE", rating = "critical", severity = new { cvss = 9.8 }, kev = true, activelyExploited = true, publicExploit = true, @fixed = new[] { "8.0.15" }, url = "https://cve.now/CVE-2025-1" },
                    new { id = "CVE-2025-1", title = "RCE dup (aspnet package)", rating = "critical", severity = new { cvss = 9.8 }, kev = true, @fixed = new[] { "8.0.15" } },
                    new { id = "CVE-2025-2", title = "DoS", rating = "", severity = new { cvss = 7.5 }, kev = false, @fixed = Array.Empty<string>() }
                }
            });
        })));

        var result = await feed.LookupAsync("dotnet", "8.0.11");
        Assert.Equal("/api/v1/check", path);
        using (var doc = JsonDocument.Parse(body!))
        {
            var pkgs = doc.RootElement.GetProperty("packages").EnumerateArray().ToList();
            Assert.All(pkgs, p => Assert.Equal("nuget", p.GetProperty("ecosystem").GetString()));
            Assert.All(pkgs, p => Assert.Equal("8.0.11", p.GetProperty("version").GetString()));
            Assert.Contains(pkgs, p => p.GetProperty("name").GetString() == "Microsoft.NETCore.App.Runtime.linux-x64");
            Assert.Contains(pkgs, p => p.GetProperty("name").GetString() == "Microsoft.AspNetCore.App.Runtime.linux-x64");
        }

        Assert.Equal(2, result.Count);
        var rce = result.Single(r => r.Id == "CVE-2025-1");
        Assert.True(rce.Kev);
        Assert.Equal("critical", rce.Severity);
        Assert.Equal(["8.0.15"], rce.FixedIn);
        Assert.Equal("high", result.Single(r => r.Id == "CVE-2025-2").Severity);
    }

    [Fact]
    public async Task CveNow_Search_Uses_Affects_Query_Pages_And_Maps_RateLimit()
    {
        var urls = new List<string>();
        var feed = new CveNowFeed(new HttpClient(new FakeHandler((req, _) =>
        {
            var url = Uri.UnescapeDataString(req.RequestUri!.AbsoluteUri);
            urls.Add(url);
            return url.Contains("cursor=", StringComparison.Ordinal)
                ? Json(new { entries = new[] { new { id = "CVE-2", title = "b", severity = "low", cvss = 2.0, kev = false, exploit = false } } })
                : Json(new { entries = new[] { new { id = "CVE-1", title = "a", severity = "critical", cvss = 9.2, kev = true, exploit = true } }, next_cursor = "c2" });
        })), "https://cve.example");

        var result = await feed.LookupAsync("nodejs", "20.20.2");
        Assert.Equal(2, result.Count);
        Assert.Contains("q=affects:node@20.20.2 type:cve", urls[0]);
        Assert.StartsWith("https://cve.example/api/v1/search", urls[0]);
        Assert.Contains("cursor=c2", urls[1]);

        Assert.False(feed.Supports("java"));
        Assert.True(feed.Supports("python"));

        var limited = new CveNowFeed(new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests))));
        var ex = await Assert.ThrowsAsync<VulnerabilityFeedException>(() => limited.LookupAsync("python", "3.12.16"));
        Assert.True(ex.RateLimited);
    }

    [Fact]
    public void ThreatIntelFactory_Validates_Feed_Settings()
    {
        var repoPath = Path.Combine(_tempDir, "factory.sqlite");
        using var repo = new SqliteLedgerRepository(repoPath);

        Assert.Equal("cve.now", ThreatIntelFactory.Create("azure", repo, _ => null).FeedName);
        Assert.Contains("offline", ThreatIntelFactory.Create("demo", repo, _ => null).FeedName);
        Assert.Null(ThreatIntelFactory.Create("azure", repo, k => k == "CANOPY_CVE_FEED" ? "off" : null).FeedName);
        Assert.Throws<ArgumentException>(() => ThreatIntelFactory.Create("azure", repo, k => k == "CANOPY_CVE_FEED" ? "nvd" : null));
        Assert.Throws<ArgumentException>(() => ThreatIntelFactory.Create("azure", repo, k => k switch
        {
            "CANOPY_CVE_FEED" => "cvenow",
            "CANOPY_CVE_NOW_URL" => "http://insecure.example",
            _ => null
        }));
    }

    // ---------- Enrichment, caching, degradation ----------

    private sealed class CountingFeed(Func<string, string, List<VulnerabilityRef>> lookup) : IVulnerabilityFeed
    {
        public List<string> Calls { get; } = new();
        public Exception? Throw { get; set; }
        public string Name => "fake";
        public bool Supports(string stack) => stack is "dotnet" or "nodejs" or "python";

        public Task<List<VulnerabilityRef>> LookupAsync(string stack, string version, CancellationToken ct = default)
        {
            Calls.Add($"{stack}@{version}");
            if (Throw is not null)
            {
                throw Throw;
            }

            return Task.FromResult(lookup(stack, version));
        }
    }

    private static ComputeProfile Profile(string exposure, params (string Stack, string Version)[] runtimes) => new()
    {
        HostingKind = "App Service",
        Runtimes = runtimes.Select(r => new RuntimeRef { Stack = r.Stack, Version = r.Version, Raw = $"{r.Stack}|{r.Version}" }).ToList(),
        Network = new NetworkProfile { Exposure = exposure }
    };

    [Fact]
    public async Task Enrich_Assumes_Latest_Patch_For_Platform_Runtimes_Caches_And_Falls_Back()
    {
        var dbPath = Path.Combine(_tempDir, "intel.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        using var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);

        var feed = new CountingFeed((stack, _) => stack == "dotnet"
            ? [new VulnerabilityRef { Id = "CVE-X", Severity = "high", Cvss = 7.5, Kev = true }]
            : []);
        var now = Now;
        var intel = new ThreatIntelService(feed, LifecycleCatalog.LoadBundled(), repo, () => now, TimeSpan.FromHours(24));

        var a = Profile(NetworkProfile.ExposureInternetDirect, ("dotnet", "6.0"), ("java", "17"));
        var b = Profile(NetworkProfile.ExposurePrivate, ("dotnet", "6.0"), ("dotnet", "8.0.11"));
        await intel.EnrichAsync([a, b]);

        // Platform-managed 6.0 → latest patch 6.0.36 (assumed); exact 8.0.11 checked as-is; same key looked up once.
        Assert.Equal(["dotnet@6.0.36", "dotnet@8.0.11"], feed.Calls.OrderBy(x => x));
        var dn6 = a.Runtimes[0];
        Assert.Equal(LifecycleStatus.EndOfLife, dn6.Lifecycle!.Status);
        Assert.Equal(VulnerabilitySummary.StatusChecked, dn6.Vulnerabilities!.Status);
        Assert.True(dn6.Vulnerabilities.AssumedPatch);
        Assert.Equal("6.0.36", dn6.Vulnerabilities.CheckedVersion);
        Assert.Equal(1, dn6.Vulnerabilities.Kev);
        Assert.False(b.Runtimes[1].Vulnerabilities!.AssumedPatch);

        // Java isn't covered by the feed: lifecycle still evaluated, vulnerabilities explicitly "not covered".
        Assert.Equal(LifecycleStatus.Supported, a.Runtimes[1].Lifecycle!.Status);
        Assert.Equal(VulnerabilitySummary.StatusNotCovered, a.Runtimes[1].Vulnerabilities!.Status);

        // Within TTL: served from the ledger cache with no new calls.
        feed.Calls.Clear();
        var c = Profile(NetworkProfile.ExposurePrivate, ("dotnet", "6.0"));
        await intel.EnrichAsync([c]);
        Assert.Empty(feed.Calls);
        Assert.Equal(1, c.Runtimes[0].Vulnerabilities!.Kev);

        // Past TTL and the feed is down: stale cache is reused rather than dropping known findings.
        now = Now.AddDays(2);
        feed.Throw = new VulnerabilityFeedException("down");
        var d = Profile(NetworkProfile.ExposurePrivate, ("dotnet", "6.0"), ("nodejs", "20"));
        await intel.EnrichAsync([d]);
        Assert.Equal(VulnerabilitySummary.StatusChecked, d.Runtimes[0].Vulnerabilities!.Status);
        Assert.Equal(1, d.Runtimes[0].Vulnerabilities!.Kev);
        Assert.Equal(VulnerabilitySummary.StatusUnavailable, d.Runtimes[1].Vulnerabilities!.Status);

        // Rate limiting stops further calls in the same scan.
        feed.Calls.Clear();
        feed.Throw = new VulnerabilityFeedException("429", rateLimited: true);
        var e = Profile(NetworkProfile.ExposurePrivate, ("python", "3.12"), ("python", "3.13"), ("nodejs", "22"));
        await intel.EnrichAsync([e]);
        Assert.Single(feed.Calls);
        Assert.All(e.Runtimes, r => Assert.Equal(VulnerabilitySummary.StatusUnavailable, r.Vulnerabilities!.Status));
    }

    [Fact]
    public void Risk_Is_Explainable_And_Scales_With_Exposure()
    {
        var intel = new ThreatIntelService(null, LifecycleCatalog.LoadBundled());
        RuntimeRef Rt(string stack, string version, int kev = 0, int high = 0)
        {
            var rt = new RuntimeRef { Stack = stack, Version = version };
            rt.Lifecycle = intel.Lifecycle.Evaluate(stack, version, Now);
            rt.Vulnerabilities = new VulnerabilitySummary { Status = VulnerabilitySummary.StatusChecked, Kev = kev, High = high, Total = kev + high };
            return rt;
        }

        var exposedKev = new ComputeProfile { Runtimes = [Rt("nodejs", "20", kev: 1)], Network = new NetworkProfile { Exposure = NetworkProfile.ExposureViaGateway } };
        var r1 = WorkloadRisk.ForResource(exposedKev);
        Assert.Equal(WorkloadRisk.Critical, r1.Level);
        Assert.Contains(r1.Reasons, r => r.Contains("known-exploited", StringComparison.Ordinal));

        var privateKev = new ComputeProfile { Runtimes = [Rt("nodejs", "20", kev: 1)], Network = new NetworkProfile { Exposure = NetworkProfile.ExposurePrivate } };
        Assert.Equal(WorkloadRisk.High, WorkloadRisk.ForResource(privateKev).Level);

        var eolPublic = new ComputeProfile { Runtimes = [Rt("dotnet", "6.0")], Network = new NetworkProfile { Exposure = NetworkProfile.ExposureInternetDirect } };
        var r3 = WorkloadRisk.ForResource(eolPublic);
        Assert.Equal(WorkloadRisk.High, r3.Level);
        Assert.Contains(r3.Reasons, r => r.Contains(".NET 6.0 is end of life since 2024-11-12", StringComparison.Ordinal));
        Assert.Contains("Reachable from any internet address", r3.Reasons);

        var clean = new ComputeProfile { Runtimes = [Rt("dotnet", "10.0")], Network = new NetworkProfile { Exposure = NetworkProfile.ExposurePrivate } };
        Assert.Equal(WorkloadRisk.None, WorkloadRisk.ForResource(clean).Level);

        var combined = WorkloadRisk.Combine([clean, eolPublic, null]);
        Assert.Equal(WorkloadRisk.High, combined.Level);
    }

    // ---------- End-to-end: demo scan, signatures, landscape, scoping, cards ----------

    private (CanopyConfig Cfg, LedgerDatabase Db, LedgerService Ledger, DemoCloudAdapter Cloud) DemoEnv(string name, Func<DateTimeOffset>? clock = null)
    {
        var dbPath = Path.Combine(_tempDir, name);
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var db = new LedgerDatabase(dbPath);
        db.Initialise(cfg);
        var repo = new SqliteLedgerRepository(db);
        var intel = new ThreatIntelService(StaticVulnerabilityFeed.LoadBundledDemo(), LifecycleCatalog.LoadBundled(), repo, clock ?? (() => Now));
        return (cfg, db, new LedgerService(db, cfg, clock ?? (() => Now), intel), new DemoCloudAdapter(db, cfg));
    }

    [Fact]
    public async Task Demo_Scan_Persists_Compute_And_Builds_Scoped_Landscape()
    {
        var (_, _, ledger, cloud) = DemoEnv("landscape.sqlite");
        await ledger.ScanAsync(cloud);

        var ops = ledger.GetThreatLandscape(true, new HashSet<string>());
        Assert.Equal(2, ops.Summary.ComputeResources);
        Assert.Equal(2, ops.Summary.InternetExposed);
        // .NET 6 (EOL 2024-11-12) and Node.js 20 (EOL 2026-04-30) are both past end of life on 2026-12-03.
        Assert.Equal(2, ops.Summary.EndOfLifeRuntimes);
        Assert.True(ops.Summary.KnownExploited >= 1);
        Assert.Equal(1, ops.Summary.Exposure[NetworkProfile.ExposureInternetDirect]);
        Assert.Equal(1, ops.Summary.Exposure[NetworkProfile.ExposureViaGateway]);

        // EOL runtimes sort first, then by known-exploited count.
        Assert.Equal("nodejs", ops.Runtimes[0].Stack);
        Assert.All(ops.Runtimes, r => Assert.Equal(LifecycleStatus.EndOfLife, r.Lifecycle!.Status));
        Assert.Contains("Payroll", ops.Runtimes.Single(r => r.Stack == "dotnet").Workloads);

        var node = ops.Runtimes.Single(r => r.Stack == "nodejs");
        Assert.Equal(1, node.Vulnerabilities!.Kev);
        Assert.Equal("20.20.2", node.Vulnerabilities.CheckedVersion);

        // KEV + internet-exposed first in top vulnerabilities.
        Assert.True(ops.TopVulnerabilities[0].Vulnerability.Kev);
        Assert.Equal(1, ops.TopVulnerabilities[0].InternetExposedCount);
        Assert.Equal("cve.now (offline demo snapshot)", ops.Sources["vulnerabilities"]);

        // Workload risk is attached to the view.
        var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll");
        Assert.NotNull(payroll.Risk);
        Assert.Equal(WorkloadRisk.High, payroll.Risk.Level);
        var web = payroll.Members.Single(m => m.Name == "payroll-web");
        Assert.NotNull(web.Compute);
        Assert.Equal("DOTNETCORE|6.0", web.Compute.Runtimes[0].Raw);
        Assert.Null(payroll.Members.Single(m => m.Name == "payrolldocs").Compute);

        // Archive has no compute resources → no risk object.
        Assert.Null(ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Archive").Risk);

        // Reviewers only see their own team's workloads; unknown teams see nothing.
        var finance = ledger.GetThreatLandscape(false, new HashSet<string> { "finance" });
        Assert.All(finance.Resources, r => Assert.Equal("finance", r.Team));
        Assert.Contains(finance.Resources, r => r.Name == "payroll-web");
        Assert.Empty(ledger.GetThreatLandscape(false, new HashSet<string> { "nobody" }).Resources);
    }

    [Fact]
    public async Task Runtime_Change_Invalidates_Confirmation_But_Cve_Churn_Does_Not()
    {
        var (cfg, db, ledger, cloud) = DemoEnv("signature.sqlite");
        await ledger.ScanAsync(cloud);
        var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll");
        var confirmed = ledger.Decide(payroll.Id, "demo-reviewer", payroll.Revision, "confirm", "finance", "confidential", "high");
        Assert.Equal("Confirmed", confirmed.Status);

        // Same runtimes, different CVE results (feed churn) → still confirmed.
        var noisyIntel = new ThreatIntelService(
            new CountingFeed((_, _) => [new VulnerabilityRef { Id = "CVE-NEW", Severity = "critical", Cvss = 9.9 }]),
            LifecycleCatalog.LoadBundled(),
            utcNow: () => Now);
        var noisyLedger = new LedgerService(db, cfg, () => Now, noisyIntel);
        await noisyLedger.ScanAsync(new StubCloud(await Collect(cloud.InventoryAsync())));
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        // Runtime upgrade (6.0 → 8.0) is a material change → confirmation invalidated.
        var upgraded = await Collect(cloud.InventoryAsync());
        upgraded.Single(r => r.Name == "payroll-web").Compute!.Runtimes =
            [new RuntimeRef { Stack = "dotnet", Version = "8.0", Raw = "DOTNETCORE|8.0" }];
        await ledger.ScanAsync(new StubCloud(upgraded));
        Assert.Null(ledger.GetWorkload(payroll.Id).Confirmed);
    }

    [Fact]
    public async Task Review_Card_Includes_Threat_Risk_Fact()
    {
        var (cfg, db, ledger, cloud) = DemoEnv("cards.sqlite");
        await ledger.ScanAsync(cloud);
        var notifications = new NotificationService(db, cfg, ledger, utcNow: () => Now);

        var payloads = new List<string>();
        Task Deliver(CanopyConfig _, string __, object payload, CancellationToken ___)
        {
            payloads.Add(JsonSerializer.Serialize(payload));
            return Task.CompletedTask;
        }

        await notifications.NotifyAsync(Deliver);
        var card = Assert.Single(payloads);
        Assert.Contains("Threat risk", card);
        Assert.Contains("High", card);
        Assert.Contains("end of life", card);
    }

    [Fact]
    public async Task Legacy_Sqlite_Database_Without_Compute_Column_Is_Migrated()
    {
        var dbPath = Path.Combine(_tempDir, "legacy.sqlite");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            LedgerDatabase.ExecuteNonQuery(conn, """
                CREATE TABLE resources(id TEXT PRIMARY KEY, workload TEXT, name TEXT, kind TEXT, tags TEXT, posture TEXT);
                """);
        }

        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var db = new LedgerDatabase(dbPath);
        db.Initialise(cfg);
        db.Initialise(cfg); // idempotent

        using (var conn = db.Connect())
        {
            Assert.Equal(1L, LedgerDatabase.ExecuteScalar<long>(conn, "SELECT count(*) FROM pragma_table_info('resources') WHERE name='compute'"));
        }

        var ledger = new LedgerService(db, cfg, () => Now);
        await ledger.ScanAsync(new DemoCloudAdapter(db, cfg));
        var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll");
        Assert.NotNull(payroll.Members.Single(m => m.Name == "payroll-web").Compute);

        // Without a threat-intel service, lifecycle/CVE fields stay empty but the catalogue still renders.
        var landscape = ledger.GetThreatLandscape(true, new HashSet<string>());
        Assert.Equal(2, landscape.Summary.ComputeResources);
        Assert.Null(landscape.Sources["vulnerabilities"]);
    }

    // ---------- helpers ----------

    private static string Query(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("query").GetString() ?? string.Empty;
    }

    private static async Task<List<CloudResource>> Collect(IAsyncEnumerable<CloudResource> source)
    {
        var list = new List<CloudResource>();
        await foreach (var r in source)
        {
            list.Add(r);
        }

        return list;
    }

    private static CanopyConfig CreateAzureConfig() => new()
    {
        Mode = "azure",
        Subscriptions = [Sub],
        Operators = ["ops"],
        Teams = new Dictionary<string, TeamConfig>
        {
            ["finance"] = new() { Name = "Finance", Contact = "f@example.org", Members = ["r"], WorkflowEnv = "W" }
        },
        TagKeys = new TagKeysConfig { Owner = "ownerTeam", Classification = "dataClassification", Criticality = "businessCriticality" },
        Classification = new Dictionary<string, string> { ["public"] = "Public" },
        Criticality = new Dictionary<string, string> { ["low"] = "Low" }
    };

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed class StubCloud(List<CloudResource> rows) : ICloudAdapter
    {
        public async IAsyncEnumerable<CloudResource> InventoryAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var r in rows)
            {
                yield return r;
            }

            await Task.CompletedTask;
        }

        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());

        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeTokenProvider : IArmTokenProvider
    {
        public Task<string> GetTokenAsync(CancellationToken ct = default) => Task.FromResult("fixture-token");
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public FakeHandler(Func<string, HttpResponseMessage> responder) => _responder = (_, b) => responder(b);

        public FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            return _responder(request, body);
        }
    }
}
