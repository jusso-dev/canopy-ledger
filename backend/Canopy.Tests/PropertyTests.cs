using System.Text.Json;
using Canopy.Core.Auth;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Inventory;
using Canopy.Core.Observability;
using Canopy.Core.ThreatIntel;
using Xunit;

namespace Canopy.Tests;

/// <summary>
/// Deterministic property-based tests turning every historical bug/hardening fix in git history
/// and every Z3 formal-verification counterexample (INV-R1..R6, INV-T1, INV-L2..L3, INV-N3, INV-C1..C2)
/// into executable randomized invariants.
/// </summary>
public sealed class PropertyTests : IDisposable
{
    private const string Sub = "11111111-1111-4111-8111-111111111111";
    private readonly string _tempDir;

    public PropertyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-prop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    private static string RandStr(Random rng, int maxLen, string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_./:|@?=#\\ \t\r\n")
    {
        var len = rng.Next(0, maxLen + 1);
        var chars = new char[len];
        for (var i = 0; i < len; i++) chars[i] = alphabet[rng.Next(alphabet.Length)];
        return new string(chars);
    }

    // ---------- Historical Bug / Hardening Properties ----------

    [Fact]
    public void Prop_H1_GenerateVersion_Always_In_Ieee754_Safe_Integer_Range()
    {
        const long maxSafeJsInt = 9_007_199_254_740_991L; // 2^53 - 1
        for (var i = 0; i < 2000; i++)
        {
            var v = LedgerService.GenerateVersion();
            Assert.InRange(v, 1L, maxSafeJsInt);
        }
    }

    [Fact]
    public void Prop_H2_CanonicalJson_And_ComputeSignature_Are_Permutation_Invariant()
    {
        var rng = new Random(1002);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "h2.sqlite"));

        for (var t = 0; t < 150; t++)
        {
            var keys = Enumerable.Range(0, rng.Next(1, 10)).Select(i => $"k{i}_{RandStr(rng, 4, "abcxyz01")}").Distinct().ToList();
            var pairs = keys.Select(k => (k, RandStr(rng, 12, "abc123 +<>\""))).ToList();

            var d1 = pairs.ToDictionary(x => x.k, x => x.Item2, StringComparer.Ordinal);
            var d2 = pairs.OrderBy(_ => rng.Next()).ToDictionary(x => x.k, x => x.Item2, StringComparer.Ordinal);
            Assert.Equal(CanonicalJson.Dump(d1), CanonicalJson.Dump(d2));

            var recs = Enumerable.Range(0, rng.Next(1, 8)).Select(i => new ResourceRecord
            {
                Id = $"/subscriptions/{Sub}/resourcegroups/rg/providers/microsoft.web/sites/app-{i}",
                Name = $"app-{i}", Kind = "Microsoft.Web/sites", Tags = d1,
                Posture = "Enabled", PostureDetails = PostureDetails.Create("Enabled", i, "Deny", i)
            }).ToList();
            var shuffled = recs.OrderBy(_ => rng.Next()).ToList();
            Assert.Equal(LedgerService.ComputeSignature(recs, cfg), LedgerService.ComputeSignature(shuffled, cfg));
        }
    }

    [Fact]
    public void Prop_H3_ResourceIdValidator_Rejects_Traversal_And_OutOfScope_And_Is_Idempotent()
    {
        var rng = new Random(1003);
        string[] subs = [Sub];
        string[] badTokens = ["..", ".", "a%2fb", "x?y", "x#y", "a\\b", ""];

        for (var t = 0; t < 400; t++)
        {
            var rg = "rg-" + RandStr(rng, 8, "abcXYZ09");
            var name = "res-" + RandStr(rng, 8, "abcXYZ09");
            var valid = $"/Subscriptions/{Sub.ToUpperInvariant()}/ResourceGroups/{rg}/Providers/Microsoft.Web/sites/{name}";
            var norm = ResourceIdValidator.CheckedId(valid, subs);
            Assert.Equal(valid.ToLowerInvariant(), norm);
            Assert.Equal(norm, ResourceIdValidator.CheckedId(norm, subs)); // idempotent

            // Mutate with traversal / forbidden chars / wrong sub -> must reject
            var bad = badTokens[rng.Next(badTokens.Length)];
            var mutated = rng.Next(3) switch
            {
                0 => $"/subscriptions/{Sub}/resourceGroups/{bad}/providers/Microsoft.Web/sites/{name}",
                1 => $"/subscriptions/{Guid.NewGuid()}/resourceGroups/{rg}/providers/Microsoft.Web/sites/{name}",
                _ => $"/subscriptions/{Sub}/resourceGroups/{rg}/providers/Microsoft.Web/sites/{bad}"
            };
            Assert.Throws<ArgumentException>(() => ResourceIdValidator.CheckedId(mutated, subs));
        }
    }

    [Fact]
    public void Prop_H4_MergeTags_Is_NonDestructive_And_CaseInsensitive_Complete()
    {
        var rng = new Random(1004);
        for (var t = 0; t < 250; t++)
        {
            var existing = new Dictionary<string, string>(StringComparer.Ordinal);
            var nExist = rng.Next(0, 8);
            for (var i = 0; i < nExist; i++) existing[$"tag{i}"] = $"v{rng.Next(100)}";
            existing["unrelated_" + t] = "keep-me";

            var changes = new Dictionary<string, string>(StringComparer.Ordinal);
            var nChg = rng.Next(0, 5);
            for (var i = 0; i < nChg; i++)
            {
                var k = rng.Next(2) == 0 ? $"TAG{i}" : $"newTag{i}";
                changes[k] = $"patched_{rng.Next(100)}";
            }

            var merged = TagHelpers.MergeTags(existing, changes);
            Assert.Equal("keep-me", TagHelpers.GetTag(merged, "unrelated_" + t));
            foreach (var (k, v) in changes) Assert.Equal(v, TagHelpers.GetTag(merged, k));
            foreach (var (k, v) in existing)
                if (!changes.Keys.Any(ck => ck.Equals(k, StringComparison.OrdinalIgnoreCase)))
                    Assert.Equal(v, TagHelpers.GetTag(merged, k));
        }
    }

    [Fact]
    public void Prop_H5_SessionCookie_RoundTrips_And_Rejects_Any_SingleChar_Tampering()
    {
        var rng = new Random(1005);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "h5.sqlite"));
        var idSvc = new IdentityService(cfg, new string('a', 64));

        for (var t = 0; t < 200; t++)
        {
            var actor = "actor-" + RandStr(rng, 10, "abcdef0123456789");
            var csrf = "csrf-" + RandStr(rng, 16, "abcdef0123456789");
            var cookie = idSvc.CreateSessionCookie(actor, csrf);

            var verified = idSvc.TryVerifySessionCookie(cookie);
            Assert.NotNull(verified);
            Assert.Equal(actor, verified.Actor);
            Assert.Equal(csrf, verified.Csrf);

            var pos = rng.Next(cookie.Length);
            var chars = cookie.ToCharArray();
            chars[pos] = chars[pos] == 'A' ? 'B' : 'A';
            Assert.Null(idSvc.TryVerifySessionCookie(new string(chars)));
        }
    }

    [Fact]
    public void Prop_H6_DemoLocality_Always_Rejects_PublicIps_And_ExternalHosts()
    {
        var rng = new Random(1006);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "h6.sqlite"));
        var idSvc = new IdentityService(cfg, new string('b', 64));

        for (var t = 0; t < 150; t++)
        {
            var a = rng.Next(1, 224);
            while (a is 10 or 127 or 172 or 192) a = rng.Next(1, 224);
            var pubIp = $"{a}.{rng.Next(256)}.{rng.Next(256)}.{rng.Next(256)}";
            Assert.Throws<ForbiddenException>(() => idSvc.Authenticate("localhost", pubIp, null, null, "GET", null));

            var badHost = $"evil-{rng.Next(1000)}.example.com";
            Assert.Throws<ForbiddenException>(() => idSvc.Authenticate(badHost, "127.0.0.1", null, null, "GET", null));
        }
    }

    [Fact]
    public void Prop_H7_Telemetry_Normalizers_Never_Leak_Raw_Secret_Substrings()
    {
        var rng = new Random(1007);
        for (var t = 0; t < 250; t++)
        {
            var secret = $"SECRET_{rng.Next(100000, 999999)}";
            var raw = $"https://hooks.example.com/{secret}?sig={secret}&Bearer={secret}";
            foreach (var normalized in new[]
            {
                CanopyTelemetry.NormalizeApplyOutcome(raw),
                CanopyTelemetry.NormalizeNotifyOutcome(raw),
                CanopyTelemetry.NormalizeMode(raw),
                CanopyTelemetry.NormalizeTrigger(raw)
            })
            {
                Assert.DoesNotContain(secret, normalized, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("https://", normalized, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void Prop_H8_PostureDetails_RoundTrip_Idempotent_NonNegative_And_HasProvenance()
    {
        var rng = new Random(1008);
        string?[] pnaVals = [null, "", "Enabled", "enabled", "DISABLED", "Unknown", "Custom"];
        string?[] aclVals = [null, "", "Allow", "deny", "Not Applicable", "Unknown"];

        for (var t = 0; t < 250; t++)
        {
            int? pe = rng.Next(-5, 10) is var x && x < -2 ? null : x;
            int? def = rng.Next(-5, 10) is var y && y < -2 ? null : y;
            var p = PostureDetails.Create(pnaVals[rng.Next(pnaVals.Length)], pe, aclVals[rng.Next(aclVals.Length)], def);
            var s1 = PostureDetails.SerializeForStorage(p);
            var rt = PostureDetails.ParseStored(s1);
            var s2 = PostureDetails.SerializeForStorage(rt);

            Assert.Equal(s1, s2);
            Assert.True(rt.PrivateEndpointCount is null or >= 0);
            Assert.True(rt.DefenderRecommendations is null or >= 0);
            Assert.NotEmpty(rt.Provenance);
            Assert.Equal(rt.Provenance.Count, rt.Provenance.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public void Prop_H9_SafeUrl_Accepts_Only_Absolute_Https()
    {
        var rng = new Random(1009);
        string[] badSchemes = ["http://", "javascript:", "data:text/html,", "file:///", "ftp://", "//", "/relative/"];
        for (var t = 0; t < 250; t++)
        {
            var path = RandStr(rng, 12, "abcdef0123456789-/");
            var bad = badSchemes[rng.Next(badSchemes.Length)] + path;
            Assert.Null(CveNowFeed.SafeUrl(bad));

            var good = $"https://cve.now/{RandStr(rng, 10, "abcdef0123456789")}";
            Assert.NotNull(CveNowFeed.SafeUrl(good));
            Assert.StartsWith("https://", CveNowFeed.SafeUrl(good)!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Prop_H10_LifecycleCatalog_DottedPrefix_And_TimeMonotonicity()
    {
        var rng = new Random(1010);
        var cat = LifecycleCatalog.LoadBundled();
        string[] stacks = ["dotnet", "nodejs", "python", "php", "java", "ubuntu", "kubernetes"];
        int Rank(string s) => s switch { LifecycleStatus.Supported => 1, LifecycleStatus.EndingSoon => 2, LifecycleStatus.EndOfLife => 3, _ => 0 };

        for (var t = 0; t < 350; t++)
        {
            var stack = stacks[rng.Next(stacks.Length)];
            var ver = $"{rng.Next(1, 25)}.{rng.Next(0, 20)}.{rng.Next(0, 15)}";
            if (cat.FindCycle(stack, ver) is { } cycle)
                Assert.True(ver == cycle.Name || ver.StartsWith(cycle.Name + ".", StringComparison.Ordinal));

            var d1 = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(rng.Next(0, 3650));
            var d2 = d1.AddDays(rng.Next(0, 1000));
            var s1 = cat.Evaluate(stack, ver, d1).Status;
            var s2 = cat.Evaluate(stack, ver, d2).Status;
            Assert.True(Rank(s1) <= Rank(s2), $"{stack} {ver}: {s1} at {d1:d} regressed to {s2} at {d2:d}");
        }
    }

    [Fact]
    public void Prop_H11_Signature_Invariant_To_CveChurn_Sensitive_To_MaterialChanges()
    {
        var rng = new Random(1011);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "h11.sqlite"));

        for (var t = 0; t < 150; t++)
        {
            ResourceRecord Make(int kev, int crit, string exposure, string lcStatus) => new()
            {
                Id = $"/subscriptions/{Sub}/resourcegroups/rg/providers/microsoft.web/sites/app-{t}",
                Name = $"app-{t}", Kind = "Microsoft.Web/sites", Tags = new() { [cfg.TagKeys.Owner] = "finance" },
                Posture = "Enabled", PostureDetails = PostureDetails.Create("Enabled"),
                Compute = new ComputeProfile
                {
                    Runtimes = [new RuntimeRef
                    {
                        Stack = "dotnet", Version = "8.0", Raw = "DOTNET|8.0",
                        Lifecycle = new LifecycleStatus { Status = lcStatus },
                        Vulnerabilities = new VulnerabilitySummary { Kev = kev, Critical = crit, Total = kev + crit }
                    }],
                    Network = new NetworkProfile { Exposure = exposure }
                }
            };

            var r1 = Make(rng.Next(0, 5), rng.Next(0, 10), NetworkProfile.ExposurePrivate, LifecycleStatus.Supported);
            var r2 = Make(rng.Next(5, 20), rng.Next(10, 50), NetworkProfile.ExposurePrivate, LifecycleStatus.Supported);
            Assert.Equal(LedgerService.ComputeSignature([r1], cfg), LedgerService.ComputeSignature([r2], cfg));

            var rEol = Make(0, 0, NetworkProfile.ExposurePrivate, LifecycleStatus.EndOfLife);
            var rPub = Make(0, 0, NetworkProfile.ExposureInternetDirect, LifecycleStatus.Supported);
            Assert.NotEqual(LedgerService.ComputeSignature([r1], cfg), LedgerService.ComputeSignature([rEol], cfg));
            Assert.NotEqual(LedgerService.ComputeSignature([r1], cfg), LedgerService.ComputeSignature([rPub], cfg));
        }
    }

    [Fact]
    public void Prop_H13_RuntimeParser_Never_Throws_And_NormalizeVersion_Is_Idempotent()
    {
        var rng = new Random(1013);
        for (var t = 0; t < 400; t++)
        {
            var s = RandStr(rng, 40);
            var norm = RuntimeParser.NormalizeVersion(s);
            Assert.Equal(norm, RuntimeParser.NormalizeVersion(norm));
            _ = RuntimeParser.ParseFxVersion(s);
            _ = RuntimeParser.InferFromImage(s);
            _ = RuntimeParser.ParseFlexRuntime(s, s);
            _ = RuntimeParser.ParseVmImage(s, s, s);
        }
    }

    // ---------- Z3 Formal Verification Counterexample Regression Properties ----------

    [Fact]
    public void Prop_Z1_INV_R6_ThreatLandscape_Agrees_With_WorkloadRisk_On_Exclusions()
    {
        var rng = new Random(2001);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "z1.sqlite"));

        for (var t = 0; t < 100; t++)
        {
            var count = rng.Next(2, 6);
            var members = Enumerable.Range(0, count).Select(i => new ResourceRecord
            {
                Id = $"/subscriptions/{Sub}/resourcegroups/rg/providers/microsoft.web/sites/app-{t}-{i}",
                Workload = $"w-{t}", Name = $"app-{t}-{i}", Kind = "Microsoft.Web/sites",
                Compute = new ComputeProfile
                {
                    Runtimes = [new RuntimeRef
                    {
                        Stack = "dotnet", Version = "6.0", Raw = "DOTNET|6.0",
                        Lifecycle = new LifecycleStatus { Status = rng.Next(2) == 0 ? LifecycleStatus.EndOfLife : LifecycleStatus.Supported },
                        Vulnerabilities = new VulnerabilitySummary { Kev = rng.Next(3) == 0 ? 1 : 0, Critical = rng.Next(0, 3) }
                    }],
                    Network = new NetworkProfile { Exposure = rng.Next(2) == 0 ? NetworkProfile.ExposureInternetDirect : NetworkProfile.ExposurePrivate }
                }
            }).ToList();

            // Exclude a random proper subset (1 .. count-1)
            var excludedCount = rng.Next(1, count);
            var exclusions = members.Take(excludedCount).Select(m => m.Id).ToList();
            var exclSet = exclusions.ToHashSet(StringComparer.Ordinal);

            var wlRisk = WorkloadRisk.Combine(members.Where(m => !exclSet.Contains(m.Id)).Select(m => m.Compute));
            var w = new WorkloadView { Id = $"w-{t}", Name = $"W{t}", Sub = Sub, Assigned = "finance", Members = members, Exclusions = exclusions, Risk = wlRisk };

            var tl = ThreatLandscapeBuilder.Build([w], cfg, null, null);
            Assert.All(tl.Resources, r => Assert.DoesNotContain(r.ResourceId, exclSet));
            var tlMaxRank = tl.Resources.Count == 0 ? 0 : tl.Resources.Max(r => WorkloadRisk.Rank(r.Risk.Level));
            Assert.Equal(WorkloadRisk.Rank(wlRisk.Level), tlMaxRank);
        }
    }

    [Fact]
    public void Prop_Z2_INV_T1_TopVulnerabilities_Is_Strictly_TopK_Under_ExposureFirst_Ranking()
    {
        var rng = new Random(2002);
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "z2.sqlite"));

        for (var t = 0; t < 100; t++)
        {
            var vulnCount = rng.Next(18, 35);
            var members = new List<ResourceRecord>();
            var expectedScore = new Dictionary<string, (bool Kev, int Exposed, bool Exploit, double Cvss, string Id)>();

            for (var i = 0; i < vulnCount; i++)
            {
                var id = $"CVE-2026-{i:D4}";
                var kev = rng.Next(5) == 0;
                var exploit = rng.Next(3) == 0;
                var cvss = Math.Round(rng.NextDouble() * 10.0, 1);
                var exposedCount = rng.Next(0, 4);
                expectedScore[id] = (kev, exposedCount, exploit, cvss, id);

                var vref = new VulnerabilityRef { Id = id, Title = id, Severity = cvss >= 9 ? "critical" : "high", Cvss = cvss, Kev = kev, Exploit = exploit };
                var totalRes = Math.Max(1, exposedCount + rng.Next(0, 2));
                for (var r = 0; r < totalRes; r++)
                {
                    var isExp = r < exposedCount;
                    members.Add(new ResourceRecord
                    {
                        Id = $"/subscriptions/{Sub}/resourcegroups/rg/providers/microsoft.web/sites/v-{t}-{i}-{r}",
                        Workload = $"w-{t}", Name = $"v-{i}-{r}", Kind = "Microsoft.Web/sites",
                        Compute = new ComputeProfile
                        {
                            Runtimes = [new RuntimeRef
                            {
                                Stack = "nodejs", Version = $"{20 + i}", Raw = $"NODE|{20 + i}",
                                Vulnerabilities = new VulnerabilitySummary { Status = VulnerabilitySummary.StatusChecked, Top = [vref], Total = 1 }
                            }],
                            Network = new NetworkProfile { Exposure = isExp ? NetworkProfile.ExposureInternetDirect : NetworkProfile.ExposurePrivate }
                        }
                    });
                }
            }

            var tl = ThreatLandscapeBuilder.Build([new WorkloadView { Id = $"w-{t}", Name = "W", Sub = Sub, Assigned = "finance", Members = members }], cfg, null, null);
            Assert.Equal(ThreatLandscapeBuilder.TopVulnerabilityLimit, tl.TopVulnerabilities.Count);

            var included = tl.TopVulnerabilities.Select(x => x.Vulnerability.Id).ToHashSet(StringComparer.Ordinal);
            var worstIncluded = expectedScore[tl.TopVulnerabilities[^1].Vulnerability.Id];

            foreach (var (id, sc) in expectedScore)
            {
                if (included.Contains(id)) continue;
                var cmp = CompareScore(sc, worstIncluded);
                Assert.True(cmp <= 0, $"Omitted {id} ({sc}) strictly outranks included {worstIncluded.Id} ({worstIncluded})");
            }
        }

        static int CompareScore((bool Kev, int Exposed, bool Exploit, double Cvss, string Id) a, (bool Kev, int Exposed, bool Exploit, double Cvss, string Id) b)
        {
            var c = a.Kev.CompareTo(b.Kev); if (c != 0) return c;
            c = a.Exposed.CompareTo(b.Exposed); if (c != 0) return c;
            c = a.Exploit.CompareTo(b.Exploit); if (c != 0) return c;
            c = a.Cvss.CompareTo(b.Cvss); if (c != 0) return c;
            return string.CompareOrdinal(b.Id, a.Id);
        }
    }

    [Fact]
    public async Task Prop_Z3_INV_L2_Scan_Invalidation_Clears_Stale_Exclusions_So_Live_Members_Never_Vanish()
    {
        var rng = new Random(2003);
        for (var t = 0; t < 25; t++)
        {
            var dbPath = Path.Combine(_tempDir, $"z3-{t}.sqlite");
            var cfg = SettingsLoader.Load("demo", null, dbPath);
            using var repo = new SqliteLedgerRepository(dbPath);
            repo.Initialise(cfg);
            var ledger = new LedgerService(repo, cfg);

            var n = rng.Next(2, 5);
            var initial = Enumerable.Range(0, n).Select(i => new CloudResource
            {
                Id = $"/subscriptions/{Sub}/resourceGroups/App{t}/providers/Microsoft.Web/sites/r-{i}",
                Name = $"r-{i}", Type = "Microsoft.Web/sites", ResourceGroup = $"App{t}", SubscriptionId = Sub,
                Tags = new() { ["workload"] = $"App{t}", [cfg.TagKeys.Owner] = "finance" },
                PublicNetworkAccess = "Enabled",
                Compute = new ComputeProfile
                {
                    Runtimes = [new RuntimeRef { Stack = "dotnet", Version = "6.0", Raw = "DOTNET|6.0", Lifecycle = new LifecycleStatus { Status = LifecycleStatus.EndOfLife } }],
                    Network = new NetworkProfile { Exposure = NetworkProfile.ExposureInternetDirect }
                }
            }).ToList();

            await ledger.ScanAsync(new ListCloud(initial));
            var w = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single();
            var exclIds = w.Members.Take(n - 1).Select(m => m.Id).ToList();
            ledger.Decide(w.Id, "demo-reviewer", w.Revision, "confirm", "finance", "confidential", "high", exclIds);

            // Next scan deletes the only non-excluded member!
            await ledger.ScanAsync(new ListCloud(initial.Take(n - 1).ToList()));
            var after = ledger.GetWorkload(w.Id);

            Assert.Null(after.Confirmed);
            Assert.Empty(after.Exclusions);
            Assert.True(after.Evidence["owner"].ContainsKey("finance"));
            Assert.NotEqual(WorkloadRisk.None, after.Risk!.Level);
        }
    }

    [Fact]
    public async Task Prop_Z4_INV_L3_Removed_Team_Invalidates_Confirmed_Status_And_Blocks_Tag_Plan()
    {
        for (var t = 0; t < 15; t++)
        {
            var dbPath = Path.Combine(_tempDir, $"z4-{t}.sqlite");
            var cfg = SettingsLoader.Load("demo", null, dbPath);
            using var repo = new SqliteLedgerRepository(dbPath);
            repo.Initialise(cfg);
            var cloud = new DemoCloudAdapter(repo, cfg);
            var ledger = new LedgerService(repo, cfg);
            await ledger.ScanAsync(cloud);

            var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll");
            var confirmed = ledger.Decide(payroll.Id, "demo-reviewer", payroll.Revision, "confirm", "finance", "confidential", "high");
            Assert.Equal("Confirmed", confirmed.Status);

            // Deconfigure the confirmed team
            cfg.Teams.Remove("finance");
            var after = ledger.GetWorkload(payroll.Id);
            Assert.NotEqual("Confirmed", after.Status);
            await Assert.ThrowsAsync<ConflictException>(() => ledger.CreatePlanAsync(cloud, payroll.Id, "demo-ops"));
        }
    }

    [Fact]
    public void Prop_Z5_INV_N3_Telemetry_Never_Misclassifies_Successful_Notification_States_As_Failed()
    {
        var rng = new Random(2005);
        string[] successStates = ["workflow-accepted", "demo-card", "reminder-accepted", "demo-reminder", "escalation-accepted", "demo-escalation"];
        for (var t = 0; t < 200; t++)
        {
            var s = successStates[rng.Next(successStates.Length)];
            var mutated = new string(s.Select(c => rng.Next(2) == 0 ? char.ToUpperInvariant(c) : c).ToArray());
            var norm = CanopyTelemetry.NormalizeNotifyOutcome($"  {mutated}  ");
            Assert.NotEqual("failed", norm);
        }
    }

    [Fact]
    public void Prop_Z6_INV_C1_C2_IpRules_DenyAll_Precedence_And_CaseInsensitive_Any()
    {
        var rng = new Random(2006);
        string[] wildcards = ["Any", "any", "ANY", "aNy", "AnY", "0.0.0.0/0", "::/0"];

        for (var t = 0; t < 250; t++)
        {
            var wc = wildcards[rng.Next(wildcards.Length)];
            var denyOnly = JsonSerializer.SerializeToElement(new { ipRules = new[] { new { action = "Deny", ipAddress = wc } } });
            Assert.False(ComputeDiscovery.AnalyzeIpRules(denyOnly).AllowsAll);

            var allowWild = JsonSerializer.SerializeToElement(new { ipDefault = "Deny", ipRules = new[] { new { action = "Allow", ipAddress = wc } } });
            Assert.True(ComputeDiscovery.AnalyzeIpRules(allowWild).AllowsAll);
        }
    }

    [Fact]
    public void Prop_Z7_INV_R1_To_R5_WorkloadRisk_Monotonicity_KevFloor_Explainability_And_Semilattice()
    {
        var rng = new Random(2007);
        string[] orderedExp = [NetworkProfile.ExposurePrivate, NetworkProfile.ExposureViaGateway, NetworkProfile.ExposureInternetRestricted, NetworkProfile.ExposureInternetDirect];
        string[] lcs = [LifecycleStatus.Unknown, LifecycleStatus.Supported, LifecycleStatus.EndingSoon, LifecycleStatus.EndOfLife];

        ComputeProfile RandProfile(string? expOverride = null) => new()
        {
            Runtimes = Enumerable.Range(0, rng.Next(0, 3)).Select(i => new RuntimeRef
            {
                Stack = "dotnet", Version = $"{6 + i}.0",
                Lifecycle = new LifecycleStatus { Status = lcs[rng.Next(lcs.Length)], EolDate = "2026-11-10" },
                Vulnerabilities = new VulnerabilitySummary { Kev = rng.Next(4) == 0 ? rng.Next(1, 4) : 0, Critical = rng.Next(0, 3), High = rng.Next(0, 3) }
            }).ToList(),
            Network = new NetworkProfile
            {
                Exposure = expOverride ?? orderedExp[rng.Next(orderedExp.Length)],
                HttpsOnly = rng.Next(3) switch { 0 => false, 1 => true, _ => null },
                MinTlsVersion = rng.Next(3) switch { 0 => "1.0", 1 => "1.2", _ => null },
                FtpsState = rng.Next(3) == 0 ? "AllAllowed" : "Disabled"
            }
        };

        for (var t = 0; t < 400; t++)
        {
            var p = RandProfile();
            var r = WorkloadRisk.ForResource(p);

            // INV-R3: Explainability biconditional
            Assert.Equal(WorkloadRisk.Rank(r.Level) > 0, r.Reasons.Count > 0);

            // INV-R2: KEV floor
            if (p.Runtimes.Any(rt => rt.Vulnerabilities?.Kev > 0))
            {
                Assert.True(WorkloadRisk.Rank(r.Level) >= WorkloadRisk.Rank(WorkloadRisk.High));
                if (p.IsInternetExposed) Assert.Equal(WorkloadRisk.Critical, r.Level);
            }

            // INV-R1: Exposure monotonicity
            var i1 = rng.Next(orderedExp.Length);
            var i2 = rng.Next(i1, orderedExp.Length);
            p.Network.Exposure = orderedExp[i1];
            var r1 = WorkloadRisk.Rank(WorkloadRisk.ForResource(p).Level);
            p.Network.Exposure = orderedExp[i2];
            var r2 = WorkloadRisk.Rank(WorkloadRisk.ForResource(p).Level);
            Assert.True(r1 <= r2);

            // INV-R4: Combine semilattice
            var a = RandProfile(); var b = RandProfile(); var c = RandProfile();
            Assert.Equal(WorkloadRisk.Combine([a, b]).Level, WorkloadRisk.Combine([b, a]).Level);
            Assert.Equal(WorkloadRisk.Combine([a, a]).Level, WorkloadRisk.ForResource(a).Level);
            var maxRank = new[] { a, b, c }.Max(x => WorkloadRisk.Rank(WorkloadRisk.ForResource(x).Level));
            Assert.Equal(maxRank, WorkloadRisk.Rank(WorkloadRisk.Combine([a, b, c]).Level));
        }
    }

    private sealed class ListCloud(List<CloudResource> items) : ICloudAdapter
    {
        public async IAsyncEnumerable<CloudResource> InventoryAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var r in items) yield return r;
            await Task.CompletedTask;
        }
        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) => Task.FromResult(new Dictionary<string, string>());
        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default) => Task.CompletedTask;
    }
}
