using System.Net;
using System.Text;
using System.Text.Json;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class PostureAndRemindersTests : IDisposable
{
    private const string Sub = "11111111-1111-4111-8111-111111111111";
    private readonly string _tempDir;

    public PostureAndRemindersTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-posture-reminders-" + Guid.NewGuid().ToString("N"));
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
            // ignore cleanup errors
        }
    }

    private (CanopyConfig Cfg, LedgerDatabase Db) CreateDemoEnv(string name = "ledger.sqlite")
    {
        var dbPath = Path.Combine(_tempDir, name);
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var db = new LedgerDatabase(dbPath);
        db.Initialise(cfg);
        return (cfg, db);
    }

    private static CanopyConfig CreateValidAzureConfig() => new()
    {
        Mode = "azure",
        TenantId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
        PublicUrl = "https://canopy.example.org",
        Subscriptions = [Sub],
        Operators = ["cccccccc-cccc-4ccc-8ccc-cccccccccccc"],
        Teams = new Dictionary<string, TeamConfig>
        {
            ["finance"] = new()
            {
                Name = "Finance Systems",
                Contact = "finance@example.org",
                Members = ["dddddddd-dddd-4ddd-8ddd-dddddddddddd"],
                WorkflowEnv = "CANOPY_TEST_FINANCE_WEBHOOK"
            }
        },
        ReviewDays = 90,
        TagKeys = new TagKeysConfig
        {
            Owner = "ownerTeam",
            Classification = "dataClassification",
            Criticality = "businessCriticality"
        },
        Classification = new Dictionary<string, string> { ["confidential"] = "Confidential" },
        Criticality = new Dictionary<string, string> { ["high"] = "High" }
    };

    [Fact]
    public void Config_Validation_Enforces_Reminder_And_Escalation_Constraints()
    {
        var cfg = CreateValidAzureConfig();
        cfg.ReminderDays = 7;
        cfg.EscalationDays = 14;
        cfg.EscalationWorkflowEnv = "CANOPY_OPS_ESCALATION_URL";
        SettingsLoader.Validate(cfg);

        cfg.ReminderDays = 0;
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.ReminderDays = 91; // > ReviewDays (90)
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.ReminderDays = 90; // == ReviewDays is valid
        SettingsLoader.Validate(cfg);

        cfg.EscalationDays = 0;
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.EscalationDays = 366;
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.EscalationDays = 365;
        SettingsLoader.Validate(cfg);

        cfg.EscalationWorkflowEnv = "";
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.EscalationWorkflowEnv = "INVALID ENV VAR!";
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));

        cfg.EscalationWorkflowEnv = null;
        SettingsLoader.Validate(cfg);
    }

    [Fact]
    public async Task Demo_Scan_Populates_Enriched_PostureDetails_And_Legacy_String_Remains_Compatible()
    {
        var (cfg, db) = CreateDemoEnv("demo-posture.sqlite");
        var cloud = new DemoCloudAdapter(db, cfg);
        var ledger = new LedgerService(db, cfg);
        await ledger.ScanAsync(cloud);

        var list = ledger.ListWorkloads(true, new HashSet<string>());
        var payroll = list.Items.Single(w => w.Name == "Payroll");

        var web = payroll.Members.Single(m => m.Name == "payroll-web");
        Assert.Equal("Enabled", web.Posture);
        Assert.NotNull(web.PostureDetails);
        Assert.Equal("Enabled", web.PostureDetails.PublicNetworkAccess);
        Assert.Equal(0, web.PostureDetails.PrivateEndpointCount);
        Assert.Equal("Not applicable", web.PostureDetails.NetworkAclDefaultAction);
        Assert.Equal(1, web.PostureDetails.DefenderRecommendations);
        Assert.Equal(["Resource Graph", "Defender for Cloud"], web.PostureDetails.Provenance);

        var storage = payroll.Members.Single(m => m.Name == "payrolldocs");
        Assert.Equal("Disabled", storage.Posture);
        Assert.NotNull(storage.PostureDetails);
        Assert.Equal("Disabled", storage.PostureDetails.PublicNetworkAccess);
        Assert.Equal(1, storage.PostureDetails.PrivateEndpointCount);
        Assert.Equal("Deny", storage.PostureDetails.NetworkAclDefaultAction);
        Assert.Equal(0, storage.PostureDetails.DefenderRecommendations);
        Assert.Equal(["Resource Graph", "Defender for Cloud"], storage.PostureDetails.Provenance);

        var sql = payroll.Members.Single(m => m.Name == "shared-sql");
        Assert.Equal("Unknown", sql.Posture);
        Assert.NotNull(sql.PostureDetails);
        Assert.Equal("Unknown", sql.PostureDetails.PublicNetworkAccess);
        Assert.Null(sql.PostureDetails.PrivateEndpointCount);
        Assert.Equal("Unknown", sql.PostureDetails.NetworkAclDefaultAction);
        Assert.Null(sql.PostureDetails.DefenderRecommendations);
        Assert.Equal(["Resource Graph"], sql.PostureDetails.Provenance);

        // Simulate legacy plain-string rows in resources.posture (pre-#26 database rows)
        using (var conn = db.Connect())
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE resources SET posture='Enabled' WHERE id=$id",
                ("$id", web.Id));
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE resources SET posture='Unknown' WHERE id=$id",
                ("$id", sql.Id));
        }

        var reloaded = ledger.GetWorkload(payroll.Id);
        var legacyWeb = reloaded.Members.Single(m => m.Name == "payroll-web");
        Assert.Equal("Enabled", legacyWeb.Posture);
        Assert.NotNull(legacyWeb.PostureDetails);
        Assert.Equal("Enabled", legacyWeb.PostureDetails.PublicNetworkAccess);
        Assert.Null(legacyWeb.PostureDetails.PrivateEndpointCount);
        Assert.Equal("Unknown", legacyWeb.PostureDetails.NetworkAclDefaultAction);
        Assert.Null(legacyWeb.PostureDetails.DefenderRecommendations);
        Assert.Equal(["Resource Graph"], legacyWeb.PostureDetails.Provenance);
    }

    [Fact]
    public async Task Material_Posture_Changes_Invalidate_Prior_Confirmation()
    {
        var (cfg, db) = CreateDemoEnv("invalidation.sqlite");
        var ledger = new LedgerService(db, cfg);

        var resource = new CloudResource
        {
            Id = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Storage/storageAccounts/payrolldocs",
            Name = "payrolldocs",
            Type = "Microsoft.Storage/storageAccounts",
            ResourceGroup = "Payroll",
            SubscriptionId = Sub,
            Tags = new Dictionary<string, string>
            {
                ["workload"] = "Payroll",
                [cfg.TagKeys.Owner] = "finance",
                [cfg.TagKeys.Classification] = "confidential",
                [cfg.TagKeys.Criticality] = "high"
            },
            PublicNetworkAccess = "Disabled",
            PrivateEndpointCount = 1,
            NetworkAclDefaultAction = "Deny",
            DefenderRecommendations = 0,
            PostureProvenance = [PostureDetails.SourceResourceGraph, PostureDetails.SourceDefenderForCloud]
        };

        await ledger.ScanAsync(new StubCloudAdapter([resource]));
        var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single();
        ledger.Decide(payroll.Id, "demo-reviewer", payroll.Revision, "confirm", "finance", "confidential", "high");
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        // Unchanged re-scan preserves confirmation
        await ledger.ScanAsync(new StubCloudAdapter([CloneResource(resource)]));
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        // 1. Changing privateEndpointCount invalidates confirmation
        var peChanged = CloneResource(resource);
        peChanged.PrivateEndpointCount = 0;
        await ledger.ScanAsync(new StubCloudAdapter([peChanged]));
        var afterPe = ledger.GetWorkload(payroll.Id);
        Assert.Null(afterPe.Confirmed);
        Assert.NotEqual("Confirmed", afterPe.Status);

        // Re-confirm, then change networkAclDefaultAction
        ledger.Decide(afterPe.Id, "demo-reviewer", afterPe.Revision, "confirm", "finance", "confidential", "high");
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        var aclChanged = CloneResource(peChanged);
        aclChanged.NetworkAclDefaultAction = "Allow";
        await ledger.ScanAsync(new StubCloudAdapter([aclChanged]));
        var afterAcl = ledger.GetWorkload(payroll.Id);
        Assert.Null(afterAcl.Confirmed);

        // Re-confirm, then change defenderRecommendations
        ledger.Decide(afterAcl.Id, "demo-reviewer", afterAcl.Revision, "confirm", "finance", "confidential", "high");
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        var defenderChanged = CloneResource(aclChanged);
        defenderChanged.DefenderRecommendations = 3;
        await ledger.ScanAsync(new StubCloudAdapter([defenderChanged]));
        var afterDefender = ledger.GetWorkload(payroll.Id);
        Assert.Null(afterDefender.Confirmed);

        var audit = ledger.GetAudit();
        Assert.True(audit.Rows.Count(r => r.Event == "review-invalidated") >= 3);
    }

    [Fact]
    public async Task AzureAdapter_Enriches_With_ResourceGraph_And_Defender_And_Degrades_Gracefully()
    {
        Assert.Contains("privateEndpointCount=array_length(properties.privateEndpointConnections)", AzureCloudAdapter.ResourceGraphQuery);
        Assert.Contains("networkAclDefaultAction=tostring(properties.networkAcls.defaultAction)", AzureCloudAdapter.ResourceGraphQuery);
        Assert.Contains("SecurityResources", AzureCloudAdapter.DefenderAssessmentsQuery);
        Assert.Contains("microsoft.security/assessments", AzureCloudAdapter.DefenderAssessmentsQuery);

        var webId = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Web/sites/payroll-web";
        var storageId = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Storage/storageAccounts/payrolldocs";

        HttpResponseMessage BuildResourcesResponse() => JsonResponse(new
        {
            data = new object[]
            {
                new
                {
                    id = webId,
                    name = "payroll-web",
                    type = "Microsoft.Web/sites",
                    resourceGroup = "Payroll",
                    subscriptionId = Sub,
                    tags = new Dictionary<string, string> { ["workload"] = "Payroll" },
                    publicNetworkAccess = "Enabled",
                    privateEndpointCount = 0,
                    networkAclDefaultAction = ""
                },
                new
                {
                    id = storageId,
                    name = "payrolldocs",
                    type = "Microsoft.Storage/storageAccounts",
                    resourceGroup = "Payroll",
                    subscriptionId = Sub,
                    tags = new Dictionary<string, string> { ["workload"] = "Payroll" },
                    publicNetworkAccess = "Disabled",
                    privateEndpointCount = 2,
                    networkAclDefaultAction = "Deny"
                }
            },
            resultTruncated = "false"
        });

        // Case 1: Defender query succeeds with active findings on payroll-web
        var enrichedHandler = new FakeHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var query = doc.RootElement.GetProperty("query").GetString() ?? string.Empty;
            if (query.StartsWith("SecurityResources", StringComparison.Ordinal))
            {
                return JsonResponse(new
                {
                    data = new[]
                    {
                        new { resourceId = webId.ToLowerInvariant(), recommendationCount = 2 }
                    }
                });
            }
            return BuildResourcesResponse();
        });

        var azureCfg = CreateValidAzureConfig();
        var adapter = new AzureCloudAdapter(azureCfg, new HttpClient(enrichedHandler), new FakeTokenProvider());
        var items = new List<CloudResource>();
        await foreach (var item in adapter.InventoryAsync())
        {
            items.Add(item);
        }

        Assert.Equal(2, items.Count);
        var web = items.Single(i => i.Name == "payroll-web");
        Assert.Equal("Enabled", web.PublicNetworkAccess);
        Assert.Equal(0, web.PrivateEndpointCount);
        Assert.Equal(2, web.DefenderRecommendations);
        Assert.Equal(["Resource Graph", "Defender for Cloud"], web.PostureProvenance);

        var storage = items.Single(i => i.Name == "payrolldocs");
        Assert.Equal("Disabled", storage.PublicNetworkAccess);
        Assert.Equal(2, storage.PrivateEndpointCount);
        Assert.Equal("Deny", storage.NetworkAclDefaultAction);
        Assert.Equal(0, storage.DefenderRecommendations);
        Assert.Equal(["Resource Graph", "Defender for Cloud"], storage.PostureProvenance);

        // Case 2: Defender query returns 403 Forbidden -> degrades gracefully with defenderRecommendations = null
        var forbiddenDefenderHandler = new FakeHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var query = doc.RootElement.GetProperty("query").GetString() ?? string.Empty;
            if (query.StartsWith("SecurityResources", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            return BuildResourcesResponse();
        });

        var degradedAdapter = new AzureCloudAdapter(azureCfg, new HttpClient(forbiddenDefenderHandler), new FakeTokenProvider());
        var degradedItems = new List<CloudResource>();
        await foreach (var item in degradedAdapter.InventoryAsync())
        {
            degradedItems.Add(item);
        }

        Assert.Equal(2, degradedItems.Count);
        Assert.All(degradedItems, item =>
        {
            Assert.Null(item.DefenderRecommendations);
            Assert.Equal(["Resource Graph"], item.PostureProvenance);
        });

        // Case 3: Defender query returns empty array -> degrades gracefully with defenderRecommendations = null
        var emptyDefenderHandler = new FakeHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var query = doc.RootElement.GetProperty("query").GetString() ?? string.Empty;
            if (query.StartsWith("SecurityResources", StringComparison.Ordinal))
            {
                return JsonResponse(new { data = Array.Empty<object>() });
            }
            return BuildResourcesResponse();
        });

        var emptyAdapter = new AzureCloudAdapter(azureCfg, new HttpClient(emptyDefenderHandler), new FakeTokenProvider());
        var emptyItems = new List<CloudResource>();
        await foreach (var item in emptyAdapter.InventoryAsync())
        {
            emptyItems.Add(item);
        }

        Assert.Equal(2, emptyItems.Count);
        Assert.All(emptyItems, item =>
        {
            Assert.Null(item.DefenderRecommendations);
            Assert.Equal(["Resource Graph"], item.PostureProvenance);
        });
    }

    [Fact]
    public async Task Reminders_Fire_After_Interval_Deduplicate_Cap_At_Two_And_Redact_Failures()
    {
        var now = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
        var (cfg, db) = CreateDemoEnv("reminders.sqlite");
        cfg.ReminderDays = 7;

        var cloud = new DemoCloudAdapter(db, cfg);
        var ledger = new LedgerService(db, cfg, () => now);
        await ledger.ScanAsync(cloud);
        var payrollId = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single(w => w.Name == "Payroll").Id;

        var notifications = new NotificationService(db, cfg, ledger, utcNow: () => now);
        var delivered = new List<(string Target, string Json)>();
        var failNext = false;

        Task Deliver(CanopyConfig _, string target, object payload, CancellationToken __)
        {
            if (failNext)
            {
                throw new HttpRequestException("https://secret-teams.invalid/token=REMINDER_SECRET_99");
            }
            delivered.Add((target, JsonSerializer.Serialize(payload)));
            return Task.CompletedTask;
        }

        // Day 0: initial review card
        var day0 = await notifications.NotifyAsync(Deliver);
        Assert.Single(day0);
        Assert.Equal("demo-card", day0[0].State);
        Assert.Single(delivered);

        // Day 6: too early for reminder
        now = now.AddDays(6);
        Assert.Empty(await notifications.NotifyAsync(Deliver));

        // Day 7: transient reminder failure must audit exception type only and stay retryable
        now = now.AddDays(1);
        failNext = true;
        var failedReminder = await notifications.NotifyAsync(Deliver);
        Assert.Single(failedReminder);
        Assert.Equal("reminder-failed", failedReminder[0].State);

        var auditAfterFail = ledger.GetAudit();
        var failAudit = auditAfterFail.Rows.First(r => r.Event == "reminder-failed");
        Assert.Contains("HttpRequestException", failAudit.Detail);
        Assert.DoesNotContain("REMINDER_SECRET_99", failAudit.Detail);

        // Day 7 retry succeeds -> reminder #1
        failNext = false;
        var reminder1 = await notifications.NotifyAsync(Deliver);
        Assert.Single(reminder1);
        Assert.Equal("demo-reminder", reminder1[0].State);
        Assert.Equal(2, delivered.Count);
        Assert.Equal("finance", delivered[1].Target);
        Assert.Contains("Reminder 1", delivered[1].Json);
        Assert.Contains($"/w/{payrollId}", delivered[1].Json);

        // Immediate repeat run is deduplicated
        Assert.Empty(await notifications.NotifyAsync(Deliver));

        // Day 13 (6 days after reminder 1): too early for reminder #2
        now = now.AddDays(6);
        Assert.Empty(await notifications.NotifyAsync(Deliver));

        // Day 14 (7 days after reminder 1): reminder #2 fires
        now = now.AddDays(1);
        var reminder2 = await notifications.NotifyAsync(Deliver);
        Assert.Single(reminder2);
        Assert.Equal("demo-reminder", reminder2[0].State);
        Assert.Equal(3, delivered.Count);
        Assert.Contains("Reminder 2", delivered[2].Json);

        // Day 21 and Day 35: capped cleanly at max 2 reminders
        now = now.AddDays(7);
        Assert.Empty(await notifications.NotifyAsync(Deliver));
        now = now.AddDays(14);
        Assert.Empty(await notifications.NotifyAsync(Deliver));

        // Verify deliveries table has exact expected cycles
        var payroll = ledger.GetWorkload(payrollId);
        using var conn = db.Connect();
        var count = LedgerDatabase.ExecuteScalar<long>(
            conn,
            "SELECT count(*) FROM deliveries WHERE workload=$wid",
            ("$wid", payrollId));
        Assert.Equal(3, count);
        Assert.Equal(1, LedgerDatabase.ExecuteScalar<long>(
            conn,
            "SELECT count(*) FROM deliveries WHERE workload=$wid AND cycle=$c",
            ("$wid", payrollId),
            ("$c", $"reminder:{payroll.Revision}:finance:{payroll.Status}:1")));
        Assert.Equal(1, LedgerDatabase.ExecuteScalar<long>(
            conn,
            "SELECT count(*) FROM deliveries WHERE workload=$wid AND cycle=$c",
            ("$wid", payrollId),
            ("$c", $"reminder:{payroll.Revision}:finance:{payroll.Status}:2")));
    }

    [Fact]
    public async Task Overdue_Escalation_Targets_EscalationWorkflowEnv_Deduplicates_And_Redacts_Secrets()
    {
        const string teamEnv = "CANOPY_TEST_FINANCE_ESC_TEAM";
        const string escalationEnv = "CANOPY_TEST_OPS_ESCALATION";
        const string teamUrl = "https://teams.example.invalid/webhook/team-token-111";
        const string escalationUrl = "https://teams.example.invalid/webhook/OPS_ESCALATION_SECRET_777";

        var prevTeam = Environment.GetEnvironmentVariable(teamEnv);
        var prevEsc = Environment.GetEnvironmentVariable(escalationEnv);
        Environment.SetEnvironmentVariable(teamEnv, teamUrl);
        Environment.SetEnvironmentVariable(escalationEnv, escalationUrl);

        try
        {
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var dbPath = Path.Combine(_tempDir, "escalation-azure.sqlite");
            var cfg = CreateValidAzureConfig();
            cfg.DbPath = dbPath;
            cfg.Teams["finance"].WorkflowEnv = teamEnv;
            cfg.EscalationDays = 7;
            cfg.EscalationWorkflowEnv = escalationEnv;
            SettingsLoader.Validate(cfg);

            var db = new LedgerDatabase(dbPath);
            db.Initialise(cfg);

            var ledger = new LedgerService(db, cfg, () => now);
            var resource = new CloudResource
            {
                Id = $"/subscriptions/{Sub}/resourceGroups/Payroll/providers/Microsoft.Web/sites/payroll-web",
                Name = "payroll-web",
                Type = "Microsoft.Web/sites",
                ResourceGroup = "Payroll",
                SubscriptionId = Sub,
                Tags = new Dictionary<string, string>
                {
                    ["workload"] = "Payroll",
                    [cfg.TagKeys.Owner] = "finance",
                    [cfg.TagKeys.Classification] = "confidential",
                    [cfg.TagKeys.Criticality] = "high"
                },
                PublicNetworkAccess = "Enabled"
            };
            await ledger.ScanAsync(new StubCloudAdapter([resource]));

            var payroll = ledger.ListWorkloads(true, new HashSet<string>()).Items.Single();
            var reviewerOid = cfg.Teams["finance"].Members[0];
            ledger.Decide(payroll.Id, reviewerOid, payroll.Revision, "confirm", "finance", "confidential", "high");

            var requests = new List<(string Url, string Body)>();
            var failEscalation = false;
            var httpHandler = new FakeHttpHandler((req, body) =>
            {
                var url = req.RequestUri!.ToString();
                requests.Add((url, body));
                if (failEscalation && url == escalationUrl)
                {
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                }
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            });

            var notifications = new NotificationService(db, cfg, ledger, new HttpClient(httpHandler), () => now);

            // Day 91 (1 day past 90-day ReviewDays): becomes Review overdue -> team card sent, no escalation yet (< 7 days past expiry)
            now = now.AddDays(91);
            var overdueInitial = await notifications.NotifyAsync();
            Assert.Single(overdueInitial);
            Assert.Equal("workflow-accepted", overdueInitial[0].State);
            Assert.Single(requests);
            Assert.Equal(teamUrl, requests[0].Url);

            // Day 96 (6 days past expiry): still before EscalationDays (7)
            now = now.AddDays(5);
            Assert.Empty(await notifications.NotifyAsync());

            // Day 97 (7 days past expiry): test failed escalation first -> audited without leaking secret URL
            now = now.AddDays(1);
            failEscalation = true;
            var failedEsc = await notifications.NotifyAsync();
            Assert.Single(failedEsc);
            Assert.Equal("escalation-failed", failedEsc[0].State);

            var auditFail = ledger.GetAudit();
            Assert.Contains(auditFail.Rows, r => r.Event == "escalation-failed" && r.Detail.Contains("InvalidOperationException"));
            Assert.DoesNotContain(auditFail.Rows, r => r.Detail.Contains("OPS_ESCALATION_SECRET_777", StringComparison.Ordinal));
            Assert.DoesNotContain(auditFail.Rows, r => r.Detail.Contains("team-token-111", StringComparison.Ordinal));

            // Retry succeeds -> escalation card posted to escalationUrl with deep link /w/{wid}
            failEscalation = false;
            var escalated = await notifications.NotifyAsync();
            Assert.Single(escalated);
            Assert.Equal("escalation-accepted", escalated[0].State);

            var escRequest = requests.Last();
            Assert.Equal(escalationUrl, escRequest.Url);
            Assert.Contains($"https://canopy.example.org/w/{payroll.Id}", escRequest.Body);
            Assert.Contains("Overdue review escalation", escRequest.Body);

            // Repeat run is deduplicated
            Assert.Empty(await notifications.NotifyAsync());

            // Audit never contains webhook secret URLs
            var finalAudit = ledger.GetAudit();
            Assert.Contains(finalAudit.Rows, r => r.Event == "escalation-accepted");
            Assert.DoesNotContain(finalAudit.Rows, r => r.Detail.Contains("OPS_ESCALATION_SECRET_777", StringComparison.Ordinal));

            // Non-HTTPS escalation URL is rejected by SendEscalationCardAsync
            Environment.SetEnvironmentVariable(escalationEnv, "http://insecure.example.invalid/hook");
            await Assert.ThrowsAsync<ValidationException>(() =>
                notifications.SendEscalationCardAsync(cfg, new { type = "message" }));
        }
        finally
        {
            Environment.SetEnvironmentVariable(teamEnv, prevTeam);
            Environment.SetEnvironmentVariable(escalationEnv, prevEsc);
        }
    }

    [Fact]
    public async Task Unconfirmed_Workload_Escalates_After_ReviewDays_Plus_EscalationDays_From_First_Delivery()
    {
        var now = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var (cfg, db) = CreateDemoEnv("unconfirmed-escalation.sqlite");
        cfg.ReviewDays = 30;
        cfg.EscalationDays = 5;
        cfg.EscalationWorkflowEnv = "CANOPY_DEMO_ESCALATION";

        var cloud = new DemoCloudAdapter(db, cfg);
        var ledger = new LedgerService(db, cfg, () => now);
        await ledger.ScanAsync(cloud);

        var notifications = new NotificationService(db, cfg, ledger, utcNow: () => now);

        // Day 0: initial demo card
        var day0 = await notifications.NotifyAsync();
        Assert.Single(day0);
        Assert.Equal("demo-card", day0[0].State);

        // Day 34 (ReviewDays + EscalationDays - 1): no escalation yet
        now = now.AddDays(34);
        Assert.Empty(await notifications.NotifyAsync());

        // Day 35 (ReviewDays + EscalationDays): escalation fires
        now = now.AddDays(1);
        var day35 = await notifications.NotifyAsync();
        Assert.Single(day35);
        Assert.Equal("demo-escalation", day35[0].State);

        // Day 36: deduplicated
        now = now.AddDays(1);
        Assert.Empty(await notifications.NotifyAsync());
    }

    private static CloudResource CloneResource(CloudResource src) => new()
    {
        Id = src.Id,
        Name = src.Name,
        Type = src.Type,
        ResourceGroup = src.ResourceGroup,
        SubscriptionId = src.SubscriptionId,
        Tags = src.Tags is null ? null : new Dictionary<string, string>(src.Tags),
        PublicNetworkAccess = src.PublicNetworkAccess,
        PrivateEndpointCount = src.PrivateEndpointCount,
        NetworkAclDefaultAction = src.NetworkAclDefaultAction,
        DefenderRecommendations = src.DefenderRecommendations,
        PostureProvenance = src.PostureProvenance?.ToList()
    };

    private static HttpResponseMessage JsonResponse(object body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    private sealed class StubCloudAdapter(IReadOnlyList<CloudResource> items) : ICloudAdapter
    {
        public async IAsyncEnumerable<CloudResource> InventoryAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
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

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            return responder(request, body);
        }
    }
}
