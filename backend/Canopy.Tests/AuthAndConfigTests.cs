using System.Text;
using System.Text.Json;
using Canopy.Core.Auth;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class AuthAndConfigTests : IDisposable
{
    private readonly string _tempDir;

    public AuthAndConfigTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-auth-tests-" + Guid.NewGuid().ToString("N"));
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
            // ignore
        }
    }

    [Fact]
    public void Demo_Host_Scope_Remote_Ip_And_Csrf_Enforced()
    {
        var dbPath = Path.Combine(_tempDir, "demo.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var db = new LedgerDatabase(dbPath);
        db.Initialise(cfg);
        var identity = new IdentityService(cfg, db.GetOrCreateSessionKey());

        // Host scope check
        Assert.Throws<ForbiddenException>(() =>
            identity.Authenticate("evil.example", "127.0.0.1", null, null, "GET", null));

        // Remote IP check when container demo is disabled
        Assert.Throws<ForbiddenException>(() =>
            identity.Authenticate("localhost", "10.0.0.5", null, null, "GET", null));

        // Loopback GET succeeds and issues cookie + CSRF
        var ctx = identity.Authenticate("localhost", "127.0.0.1", null, null, "GET", null);
        Assert.Equal("demo-ops", ctx.Actor);
        Assert.True(ctx.IsOperator);
        Assert.NotNull(ctx.SetSessionCookieValue);

        // POST without CSRF fails
        Assert.Throws<ForbiddenException>(() =>
            identity.Authenticate("localhost", "127.0.0.1", null, ctx.SetSessionCookieValue, "POST", null));

        // POST with valid CSRF succeeds
        var postCtx = identity.Authenticate("localhost", "127.0.0.1", null, ctx.SetSessionCookieValue, "POST", ctx.CsrfToken);
        Assert.Equal("demo-ops", postCtx.Actor);

        // Container bridge IP allowed when AllowContainerDemo is enabled
        cfg.AllowContainerDemo = true;
        var dockerCtx = identity.Authenticate("localhost", "172.18.0.3", null, ctx.SetSessionCookieValue, "GET", null);
        Assert.Equal("demo-ops", dockerCtx.Actor);
    }

    [Fact]
    public void Hosted_Identity_And_Demo_Database_Realm_Separation()
    {
        var dbPath = Path.Combine(_tempDir, "shared.sqlite");
        var demoCfg = SettingsLoader.Load("demo", null, dbPath);
        var db = new LedgerDatabase(dbPath);
        db.Initialise(demoCfg);

        var tenantId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var opsOid = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        var revOid = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";

        var azureCfg = new CanopyConfig
        {
            Mode = "azure",
            TenantId = tenantId,
            DbPath = dbPath,
            Subscriptions = ["11111111-1111-4111-8111-111111111111"],
            Operators = [opsOid],
            Teams = new Dictionary<string, TeamConfig>
            {
                ["finance"] = new() { Name = "Finance", Contact = "f@example.org", Members = [revOid], WorkflowEnv = "W" }
            },
            ReviewDays = 90,
            TagKeys = new TagKeysConfig { Owner = "ownerTeam", Classification = "dataClassification", Criticality = "businessCriticality" },
            Classification = new Dictionary<string, string> { ["public"] = "Public" },
            Criticality = new Dictionary<string, string> { ["low"] = "Low" }
        };
        SettingsLoader.Validate(azureCfg);

        // Reusing a demo DB in azure mode must fail!
        Assert.Throws<ArgumentException>(() => db.Initialise(azureCfg));

        var azureDbPath = Path.Combine(_tempDir, "azure.sqlite");
        azureCfg.DbPath = azureDbPath;
        var azureDb = new LedgerDatabase(azureDbPath);
        azureDb.Initialise(azureCfg);
        var identity = new IdentityService(azureCfg, azureDb.GetOrCreateSessionKey());

        // Missing header -> 401
        Assert.Throws<UnauthorizedException>(() =>
            identity.Authenticate("canopy.example.org", "10.0.0.1", null, null, "GET", null));

        static string MakePrincipal(string tid, string oid)
        {
            var payload = new
            {
                auth_typ = "aad",
                claims = new[]
                {
                    new { typ = "tid", val = tid },
                    new { typ = "oid", val = oid }
                }
            };
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        }

        // Wrong tenant -> 403
        Assert.Throws<ForbiddenException>(() =>
            identity.Authenticate("canopy.example.org", "10.0.0.1", MakePrincipal("wrong-tenant", opsOid), null, "GET", null));

        // Stranger OID -> 403
        Assert.Throws<ForbiddenException>(() =>
            identity.Authenticate("canopy.example.org", "10.0.0.1", MakePrincipal(tenantId, "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"), null, "GET", null));

        // Valid operator -> 200
        var ctx = identity.Authenticate("canopy.example.org", "10.0.0.1", MakePrincipal(tenantId, opsOid), null, "GET", null);
        Assert.Equal(opsOid, ctx.Actor);
        Assert.True(ctx.IsOperator);
    }
}
