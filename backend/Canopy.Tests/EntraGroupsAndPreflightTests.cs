using System.Net;
using System.Text;
using System.Text.Json;
using Canopy.Core.Auth;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class EntraGroupsAndPreflightTests : IDisposable
{
    private const string TenantId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string Sub1 = "11111111-1111-4111-8111-111111111111";
    private const string Sub2 = "22222222-2222-4222-8222-222222222222";
    private const string OpsGroupId = "33333333-3333-4333-8333-333333333333";
    private const string FinanceGroupId = "44444444-4444-4444-8444-444444444444";
    private const string PlatformGroupId = "55555555-5555-4555-8555-555555555555";
    private const string ExplicitOpsOid = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    private const string ExplicitMemberOid = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    private const string GroupOnlyUserOid = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";

    private readonly string _tempDir;

    public EntraGroupsAndPreflightTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-entra-preflight-tests-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Config_Validation_Allows_Group_Only_Roles_And_Validates_Guids_In_Both_Modes()
    {
        // Group-only operators and group-only team members are valid
        var azureCfg = CreateAzureConfig(
            operators: [],
            operatorGroupId: OpsGroupId.ToUpperInvariant(),
            financeMembers: [],
            financeGroupId: FinanceGroupId.ToUpperInvariant());

        SettingsLoader.Validate(azureCfg);
        Assert.Equal(OpsGroupId, azureCfg.OperatorGroupId);
        Assert.Equal(FinanceGroupId, azureCfg.Teams["finance"].EntraGroupId);

        // Neither explicit operators nor operator_group_id -> rejected
        var missingOps = CreateAzureConfig(operators: [], operatorGroupId: null, financeMembers: [ExplicitMemberOid]);
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(missingOps));

        // Neither explicit members nor entra_group_id on team -> rejected
        var missingMembers = CreateAzureConfig(operators: [ExplicitOpsOid], financeMembers: [], financeGroupId: null);
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(missingMembers));

        // Invalid operator_group_id GUID rejected in azure mode
        var badOpGroupAzure = CreateAzureConfig(operators: [ExplicitOpsOid], operatorGroupId: "not-a-guid");
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(badOpGroupAzure));

        // Invalid entra_group_id GUID rejected in azure mode
        var badTeamGroupAzure = CreateAzureConfig(operators: [ExplicitOpsOid], financeMembers: [ExplicitMemberOid], financeGroupId: "bad-guid");
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(badTeamGroupAzure));

        // Invalid GUIDs also rejected in demo mode
        var demoCfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "demo-validate.sqlite"));
        demoCfg.OperatorGroupId = "not-a-guid";
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(demoCfg));

        demoCfg.OperatorGroupId = null;
        demoCfg.Teams["finance"].EntraGroupId = "still-not-a-guid";
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(demoCfg));
    }

    [Fact]
    public async Task Graph_Resolver_Authorizes_Team_Reviewer_And_Operator_Via_Entra_Groups()
    {
        var cfg = CreateAzureConfig(
            operators: [],
            operatorGroupId: OpsGroupId,
            financeMembers: [],
            financeGroupId: FinanceGroupId,
            platformMembers: [ExplicitMemberOid],
            platformGroupId: PlatformGroupId);
        SettingsLoader.Validate(cfg);

        var capturedRequests = new List<(string Url, string? AuthHeader, string Body)>();
        var handler = new FakeHttpHandler((req, body) =>
        {
            capturedRequests.Add((req.RequestUri!.ToString(), req.Headers.Authorization?.ToString(), body));
            if (req.RequestUri!.AbsolutePath.Contains(GroupOnlyUserOid, StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { value = new[] { FinanceGroupId } });
            }

            if (req.RequestUri!.AbsolutePath.Contains(ExplicitOpsOid, StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { value = new[] { OpsGroupId } });
            }

            if (req.RequestUri!.AbsolutePath.Contains(ExplicitMemberOid, StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse(new { value = new[] { FinanceGroupId } });
            }

            return JsonResponse(new { value = Array.Empty<string>() });
        });

        var resolver = new MicrosoftGraphGroupResolver(
            cfg,
            new HttpClient(handler),
            new FakeGraphTokenProvider("graph-secret-token"));
        var identity = new IdentityService(cfg, CreateSessionKey(), resolver);

        // 1. Group-only user authorized as finance team reviewer
        var reviewerCtx = await identity.AuthenticateAsync(
            "canopy.example.org",
            "10.0.0.1",
            MakePrincipal(TenantId, GroupOnlyUserOid, name: "Jane Reviewer", preferredUsername: "jane@contoso.com"),
            null,
            "GET",
            null);

        Assert.Equal(GroupOnlyUserOid, reviewerCtx.Actor);
        Assert.False(reviewerCtx.IsOperator);
        Assert.Equal(["finance"], reviewerCtx.Teams.OrderBy(x => x).ToArray());
        Assert.Equal("Jane Reviewer", reviewerCtx.DisplayName);
        Assert.Equal("jane@contoso.com", reviewerCtx.UserPrincipalName);

        // Verify Graph HTTP request format
        Assert.Single(capturedRequests);
        Assert.Equal($"https://graph.microsoft.com/v1.0/users/{GroupOnlyUserOid}/checkMemberGroups", capturedRequests[0].Url);
        Assert.Equal("Bearer graph-secret-token", capturedRequests[0].AuthHeader);
        using (var doc = JsonDocument.Parse(capturedRequests[0].Body))
        {
            var sentGroups = doc.RootElement.GetProperty("groupIds").EnumerateArray().Select(e => e.GetString()).ToHashSet();
            Assert.Contains(OpsGroupId, sentGroups);
            Assert.Contains(FinanceGroupId, sentGroups);
            Assert.Contains(PlatformGroupId, sentGroups);
        }

        // 2. Group-only operator authorized via operator_group_id
        var opsCtx = await identity.AuthenticateAsync(
            "canopy.example.org",
            "10.0.0.1",
            MakePrincipal(TenantId, ExplicitOpsOid, name: "Alex Operator", upn: "alex@contoso.com"),
            null,
            "GET",
            null);

        Assert.True(opsCtx.IsOperator);
        Assert.Empty(opsCtx.Teams);
        Assert.Equal("Alex Operator", opsCtx.DisplayName);
        Assert.Equal("alex@contoso.com", opsCtx.UserPrincipalName);

        // 3. Explicit platform member ALSO in finance Entra group -> merged teams
        var mergedCtx = await identity.AuthenticateAsync(
            "canopy.example.org",
            "10.0.0.1",
            MakePrincipal(TenantId, ExplicitMemberOid, xmlUpn: "sam@contoso.com"),
            null,
            "GET",
            null);

        Assert.False(mergedCtx.IsOperator);
        Assert.Equal(["finance", "platform"], mergedCtx.Teams.OrderBy(x => x).ToArray());
        Assert.Null(mergedCtx.DisplayName);
        Assert.Equal("sam@contoso.com", mergedCtx.UserPrincipalName);
    }

    [Fact]
    public async Task Graph_Resolver_Caches_Within_Ttl_And_Requeries_After_Expiry()
    {
        var cfg = CreateAzureConfig(
            operators: [ExplicitOpsOid],
            operatorGroupId: OpsGroupId,
            financeMembers: [],
            financeGroupId: FinanceGroupId);
        SettingsLoader.Validate(cfg);

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var callCount = 0;

        var handler = new FakeHttpHandler((_, _) =>
        {
            callCount++;
            return JsonResponse(new { value = new[] { FinanceGroupId } });
        });

        var resolver = new MicrosoftGraphGroupResolver(
            cfg,
            new HttpClient(handler),
            new FakeGraphTokenProvider("token"),
            cacheTtl: TimeSpan.FromMinutes(5),
            timeProvider: time);

        // First call hits Graph
        var first = await resolver.CheckMemberGroupsAsync(GroupOnlyUserOid, [FinanceGroupId, OpsGroupId]);
        Assert.Contains(FinanceGroupId, first);
        Assert.Equal(1, callCount);

        // Second call within TTL (even with different group order) hits cache
        time.Advance(TimeSpan.FromMinutes(4));
        var second = await resolver.CheckMemberGroupsAsync(GroupOnlyUserOid, [OpsGroupId, FinanceGroupId]);
        Assert.Contains(FinanceGroupId, second);
        Assert.Equal(1, callCount);

        // After TTL expires, re-queries Graph
        time.Advance(TimeSpan.FromMinutes(2));
        var third = await resolver.CheckMemberGroupsAsync(GroupOnlyUserOid, [FinanceGroupId, OpsGroupId]);
        Assert.Contains(FinanceGroupId, third);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task Graph_Resolver_Fails_Closed_On_Http500_And_Timeout_Without_Breaking_Explicit_Members()
    {
        var cfg = CreateAzureConfig(
            operators: [ExplicitOpsOid],
            operatorGroupId: OpsGroupId,
            financeMembers: [ExplicitMemberOid],
            financeGroupId: FinanceGroupId,
            platformMembers: [],
            platformGroupId: PlatformGroupId);
        SettingsLoader.Validate(cfg);

        var warnings = new List<string>();
        const string secretBearerToken = "SUPER_SECRET_GRAPH_BEARER_TOKEN_12345";

        // Case 1: Graph returns HTTP 500 with sensitive response body
        var errorHandler = new FakeHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("{\"error\":{\"message\":\"SENSITIVE_BACKEND_DETAIL\"}}", Encoding.UTF8, "application/json")
        });

        var resolver500 = new MicrosoftGraphGroupResolver(
            cfg,
            new HttpClient(errorHandler),
            new FakeGraphTokenProvider(secretBearerToken),
            onWarning: warnings.Add);

        var identity500 = new IdentityService(cfg, CreateSessionKey(), resolver500);

        // Group-only user must be denied (fail closed)
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            identity500.AuthenticateAsync(
                "canopy.example.org",
                "10.0.0.1",
                MakePrincipal(TenantId, GroupOnlyUserOid),
                null,
                "GET",
                null));

        // Explicitly listed team member still works!
        var explicitCtx = await identity500.AuthenticateAsync(
            "canopy.example.org",
            "10.0.0.1",
            MakePrincipal(TenantId, ExplicitMemberOid),
            null,
            "GET",
            null);
        Assert.Equal(["finance"], explicitCtx.Teams.ToArray());

        // Case 2: Graph times out (TaskCanceledException containing sensitive text in message)
        var timeoutHandler = new FakeHttpHandler((_, _) =>
            throw new TaskCanceledException("Request timed out with secret=LEAK_ME_NOT"));

        var resolverTimeout = new MicrosoftGraphGroupResolver(
            cfg,
            new HttpClient(timeoutHandler),
            new FakeGraphTokenProvider(secretBearerToken),
            onWarning: warnings.Add);

        var identityTimeout = new IdentityService(cfg, CreateSessionKey(), resolverTimeout);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            identityTimeout.AuthenticateAsync(
                "canopy.example.org",
                "10.0.0.1",
                MakePrincipal(TenantId, GroupOnlyUserOid),
                null,
                "GET",
                null));

        var explicitOpsCtx = await identityTimeout.AuthenticateAsync(
            "canopy.example.org",
            "10.0.0.1",
            MakePrincipal(TenantId, ExplicitOpsOid),
            null,
            "GET",
            null);
        Assert.True(explicitOpsCtx.IsOperator);

        // Warnings must be sanitized: contain status/type only, never tokens or sensitive body/message text
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Contains("500", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains(nameof(TaskCanceledException), StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains(secretBearerToken, StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("SENSITIVE_BACKEND_DETAIL", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("LEAK_ME_NOT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preflight_Valid_Demo_Config_Passes_All_Checks()
    {
        var dbPath = Path.Combine(_tempDir, "preflight-demo.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        using var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);

        var envVars = new Dictionary<string, string?>
        {
            ["FINANCE_TEAMS_WORKFLOW"] = "https://workflows.example.org/finance?sig=secret1",
            ["PLATFORM_TEAMS_WORKFLOW"] = "https://workflows.example.org/platform?sig=secret2"
        };

        var preflight = new PreflightService(
            cfg,
            repo,
            getEnvironmentVariable: name => envVars.TryGetValue(name, out var val) ? val : null);

        var report = await preflight.RunAsync();
        Assert.Equal("ok", report.Status);
        Assert.Equal("demo", report.Mode);
        Assert.Equal(5, report.Checks.Count);
        Assert.All(report.Checks, c => Assert.Equal("ok", c.Status));

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("secret1", json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret2", json, StringComparison.Ordinal);
        Assert.DoesNotContain("workflows.example.org", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preflight_Flags_Missing_And_NonHttps_Workflow_Without_Leaking_Secret_Url()
    {
        var dbPath = Path.Combine(_tempDir, "preflight-workflows.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        using var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);

        // Case 1: Missing workflow env vars -> warning
        var preflightMissing = new PreflightService(
            cfg,
            repo,
            getEnvironmentVariable: _ => null);

        var missingReport = await preflightMissing.RunAsync();
        Assert.Equal("warning", missingReport.Status);
        var wfMissing = missingReport.Checks.Single(c => c.Name == "teams_workflows");
        Assert.Equal("warning", wfMissing.Status);

        var missingJson = JsonSerializer.Serialize(missingReport);
        Assert.Contains("\"status\":\"missing\"", missingJson, StringComparison.Ordinal);

        // Case 2: Non-HTTPS URL -> error, and secret URL must never appear in report JSON
        const string secretHttpUrl = "http://hooks.internal.example/workflows/trigger?sig=TOP_SECRET_WEBHOOK_TOKEN";
        var envVars = new Dictionary<string, string?>
        {
            ["FINANCE_TEAMS_WORKFLOW"] = secretHttpUrl,
            ["PLATFORM_TEAMS_WORKFLOW"] = null
        };

        var preflightInvalid = new PreflightService(
            cfg,
            repo,
            getEnvironmentVariable: name => envVars.TryGetValue(name, out var val) ? val : null);

        var invalidReport = await preflightInvalid.RunAsync();
        Assert.Equal("error", invalidReport.Status);
        var wfInvalid = invalidReport.Checks.Single(c => c.Name == "teams_workflows");
        Assert.Equal("error", wfInvalid.Status);

        var invalidJson = JsonSerializer.Serialize(invalidReport);
        Assert.Contains("\"status\":\"invalid-scheme\"", invalidJson, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"missing\"", invalidJson, StringComparison.Ordinal);
        Assert.DoesNotContain("TOP_SECRET_WEBHOOK_TOKEN", invalidJson, StringComparison.Ordinal);
        Assert.DoesNotContain("hooks.internal.example", invalidJson, StringComparison.Ordinal);
        Assert.DoesNotContain(secretHttpUrl, invalidJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preflight_Azure_Mode_Checks_Per_Subscription_ResourceGraph_And_Flags_Inaccessible_Subscriptions()
    {
        var dbPath = Path.Combine(_tempDir, "preflight-azure.sqlite");
        var cfg = CreateAzureConfig(
            operators: [ExplicitOpsOid],
            operatorGroupId: OpsGroupId,
            financeMembers: [ExplicitMemberOid],
            financeGroupId: FinanceGroupId,
            subscriptions: [Sub1, Sub2]);
        cfg.DbPath = dbPath;
        SettingsLoader.Validate(cfg);

        using var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);

        var envVars = new Dictionary<string, string?>
        {
            ["FINANCE_WORKFLOW"] = "https://prod.workflows.example/finance",
            ["PLATFORM_WORKFLOW"] = "https://prod.workflows.example/platform"
        };

        // Case 1: Both subscriptions return 200 -> ok
        var queriedSubs = new List<string>();
        var okHandler = new FakeHttpHandler((req, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("Resources | count", doc.RootElement.GetProperty("query").GetString());
            var sub = doc.RootElement.GetProperty("subscriptions")[0].GetString()!;
            queriedSubs.Add(sub);
            return JsonResponse(new { data = new[] { new { Count = 42 } } });
        });

        var okPreflight = new PreflightService(
            cfg,
            repo,
            armTokenProvider: new FakeArmTokenProvider("arm-token"),
            httpClient: new HttpClient(okHandler),
            getEnvironmentVariable: name => envVars.TryGetValue(name, out var val) ? val : null);

        var okReport = await okPreflight.RunAsync();
        Assert.Equal("ok", okReport.Status);
        Assert.Equal([Sub1, Sub2], queriedSubs);
        var subsOkCheck = okReport.Checks.Single(c => c.Name == "subscriptions");
        Assert.Equal("ok", subsOkCheck.Status);

        var entraCheck = okReport.Checks.Single(c => c.Name == "entra_groups");
        Assert.Equal("ok", entraCheck.Status);
        Assert.Contains("operator_group_id configured: yes", entraCheck.Message, StringComparison.Ordinal);

        // Case 2: Sub2 returns 403 Forbidden -> error surfacing Sub2
        var forbiddenHandler = new FakeHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var sub = doc.RootElement.GetProperty("subscriptions")[0].GetString()!;
            return sub == Sub2
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : JsonResponse(new { data = new[] { new { Count = 10 } } });
        });

        var forbiddenPreflight = new PreflightService(
            cfg,
            repo,
            armTokenProvider: new FakeArmTokenProvider("arm-token"),
            httpClient: new HttpClient(forbiddenHandler),
            getEnvironmentVariable: name => envVars.TryGetValue(name, out var val) ? val : null);

        var forbiddenReport = await forbiddenPreflight.RunAsync();
        Assert.Equal("error", forbiddenReport.Status);
        var subsForbiddenCheck = forbiddenReport.Checks.Single(c => c.Name == "subscriptions");
        Assert.Equal("error", subsForbiddenCheck.Status);
        Assert.Contains(Sub2, subsForbiddenCheck.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Sub1, subsForbiddenCheck.Message, StringComparison.Ordinal);

        // Case 3: Sub1 returns 500 InternalServerError -> error surfacing Sub1
        var serverErrHandler = new FakeHttpHandler((_, body) =>
        {
            using var doc = JsonDocument.Parse(body);
            var sub = doc.RootElement.GetProperty("subscriptions")[0].GetString()!;
            return sub == Sub1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : JsonResponse(new { data = new[] { new { Count = 5 } } });
        });

        var errPreflight = new PreflightService(
            cfg,
            repo,
            armTokenProvider: new FakeArmTokenProvider("arm-token"),
            httpClient: new HttpClient(serverErrHandler),
            getEnvironmentVariable: name => envVars.TryGetValue(name, out var val) ? val : null);

        var errReport = await errPreflight.RunAsync();
        Assert.Equal("error", errReport.Status);
        var subsErrCheck = errReport.Checks.Single(c => c.Name == "subscriptions");
        Assert.Equal("error", subsErrCheck.Status);
        Assert.Contains(Sub1, subsErrCheck.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preflight_Flags_Invalid_Config_And_Unreachable_Database()
    {
        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "unused.sqlite"));
        cfg.ReviewDays = 0; // invalid review interval

        // Pointing SQLite repository at a directory fails health check cleanly
        using var brokenRepo = new SqliteLedgerRepository(_tempDir);
        var preflight = new PreflightService(
            cfg,
            brokenRepo,
            getEnvironmentVariable: _ => "https://workflows.example.org/ok");

        var report = await preflight.RunAsync();
        Assert.Equal("error", report.Status);
        Assert.Equal("error", report.Checks.Single(c => c.Name == "config").Status);
        Assert.Equal("error", report.Checks.Single(c => c.Name == "database").Status);
        Assert.Equal("ok", report.Checks.Single(c => c.Name == "teams_workflows").Status);
    }

    private static CanopyConfig CreateAzureConfig(
        List<string>? operators = null,
        string? operatorGroupId = null,
        List<string>? financeMembers = null,
        string? financeGroupId = null,
        List<string>? platformMembers = null,
        string? platformGroupId = null,
        List<string>? subscriptions = null) => new()
        {
            Mode = "azure",
            TenantId = TenantId,
            Subscriptions = subscriptions ?? [Sub1],
            Operators = operators ?? [ExplicitOpsOid],
            OperatorGroupId = operatorGroupId,
            Teams = new Dictionary<string, TeamConfig>
            {
                ["finance"] = new()
                {
                    Name = "Finance",
                    Contact = "finance@example.org",
                    Members = financeMembers ?? [ExplicitMemberOid],
                    EntraGroupId = financeGroupId,
                    WorkflowEnv = "FINANCE_WORKFLOW"
                },
                ["platform"] = new()
                {
                    Name = "Platform",
                    Contact = "platform@example.org",
                    Members = platformMembers ?? [ExplicitMemberOid],
                    EntraGroupId = platformGroupId,
                    WorkflowEnv = "PLATFORM_WORKFLOW"
                }
            },
            ReviewDays = 90,
            TagKeys = new TagKeysConfig
            {
                Owner = "ownerTeam",
                Classification = "dataClassification",
                Criticality = "businessCriticality"
            },
            Classification = new Dictionary<string, string> { ["public"] = "Public" },
            Criticality = new Dictionary<string, string> { ["low"] = "Low" }
        };

    [Fact]
    public async Task Group_Only_Reviewer_And_Operator_Can_Confirm_Preview_And_Apply()
    {
        var dbPath = Path.Combine(_tempDir, "group-mutations.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        using var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);
        var cloud = new DemoCloudAdapter(repo, cfg);
        var ledger = new LedgerService(repo, cfg);
        await ledger.ScanAsync(cloud);

        var list = ledger.ListWorkloads(true, new HashSet<string>());
        var payroll = list.Items.Single(w => w.Name == "Payroll");

        // Group-only reviewer (not in team.Members) confirms using resolved actorTeams
        var confirmed = ledger.Decide(
            payroll.Id,
            "group-only-reviewer-oid",
            payroll.Revision,
            "confirm",
            "finance",
            "confidential",
            "high",
            actorTeams: new HashSet<string>(StringComparer.Ordinal) { "finance" },
            isOperator: false);
        Assert.Equal("Confirmed", confirmed.Status);
        Assert.Equal("group-only-reviewer-oid", confirmed.Reviewer);

        // Group-only operator (not in cfg.Operators) previews and applies using resolved isOperator
        var plan = await ledger.CreatePlanAsync(cloud, payroll.Id, "group-only-ops-oid", isOperator: true);
        Assert.Single(plan.Entries);

        var applied = await ledger.ApplyPlanAsync(cloud, plan.PlanId, "group-only-ops-oid", isOperator: true);
        Assert.Single(applied.Results);
        Assert.Equal("applied", applied.Results[0].State);
    }

    private static string CreateSessionKey() => new('a', 64);

    private static string MakePrincipal(
        string tid,
        string oid,
        string? name = null,
        string? preferredUsername = null,
        string? upn = null,
        string? xmlUpn = null)
    {
        var claims = new List<object>
        {
            new { typ = "tid", val = tid },
            new { typ = "oid", val = oid }
        };

        if (name is not null)
        {
            claims.Add(new { typ = "name", val = name });
        }

        if (preferredUsername is not null)
        {
            claims.Add(new { typ = "preferred_username", val = preferredUsername });
        }

        if (upn is not null)
        {
            claims.Add(new { typ = "upn", val = upn });
        }

        if (xmlUpn is not null)
        {
            claims.Add(new { typ = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn", val = xmlUpn });
        }

        var payload = new
        {
            auth_typ = "aad",
            claims
        };
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
    }

    private static HttpResponseMessage JsonResponse(object body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

    private sealed class FakeGraphTokenProvider(string token) : IGraphTokenProvider
    {
        public Task<string> GetTokenAsync(CancellationToken ct = default) => Task.FromResult(token);
    }

    private sealed class FakeArmTokenProvider(string token) : IArmTokenProvider
    {
        public Task<string> GetTokenAsync(CancellationToken ct = default) => Task.FromResult(token);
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

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
