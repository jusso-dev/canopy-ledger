using System.Net;
using System.Text.Json;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class NotificationServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CanopyConfig _cfg;
    private readonly LedgerDatabase _db;
    private readonly LedgerService _ledger;
    private readonly NotificationService _notifications;
    private readonly string _payrollId;

    public NotificationServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-notify-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "ledger.sqlite");

        _cfg = SettingsLoader.Load("demo", null, dbPath);
        _db = new LedgerDatabase(dbPath);
        _db.Initialise(_cfg);
        var cloud = new DemoCloudAdapter(_db, _cfg);
        _ledger = new LedgerService(_db, _cfg);
        _ledger.ScanAsync(cloud).GetAwaiter().GetResult();
        _notifications = new NotificationService(_db, _cfg, _ledger);

        using var conn = _db.Connect();
        _payrollId = LedgerDatabase.ExecuteScalar<string>(conn, "SELECT id FROM workloads WHERE name='Payroll'")!;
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
    public async Task Notifications_Retry_Dedupe_Expiry_And_Redact_Secrets()
    {
        var shouldFail = true;
        string? deliveredTeam = null;
        string? deliveredJson = null;

        Task Deliver(CanopyConfig cfg, string team, object payload, CancellationToken ct)
        {
            if (shouldFail)
            {
                throw new InvalidOperationException("https://secret-webhook.example/token=SUPERSECRET");
            }
            deliveredTeam = team;
            deliveredJson = JsonSerializer.Serialize(payload);
            return Task.CompletedTask;
        }

        var failed = await _notifications.NotifyAsync(Deliver);
        Assert.Single(failed);
        Assert.Equal("failed", failed[0].State);

        shouldFail = false;
        var sent = await _notifications.NotifyAsync(Deliver);
        Assert.Single(sent);
        Assert.Equal("finance", deliveredTeam);
        Assert.NotNull(deliveredJson);
        Assert.Contains($"/w/{_payrollId}", deliveredJson);

        // Deduplicated on same revision and status
        var deduped = await _notifications.NotifyAsync(Deliver);
        Assert.Empty(deduped);

        // Confirmed suppresses notifications
        var w = _ledger.GetWorkload(_payrollId);
        _ledger.Decide(_payrollId, "demo-reviewer", w.Revision, "confirm", "finance", "confidential", "high");
        Assert.Empty(await _notifications.NotifyAsync(Deliver));

        // Overdue review triggers fresh notification
        using (var conn = _db.Connect())
        {
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE workloads SET confirmed='2000-01-01T00:00:00+00:00' WHERE id=$id",
                ("$id", _payrollId));
        }

        var overdue = await _notifications.NotifyAsync(Deliver);
        Assert.Single(overdue);

        // Ensure webhook URL secret never reached audit table
        var audit = _ledger.GetAudit();
        Assert.DoesNotContain(audit.Rows, r => r.Detail.Contains("SUPERSECRET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendCard_Rejects_Redirect_And_Accepts_202()
    {
        var envKey = _cfg.Teams["finance"].WorkflowEnv;
        var prior = Environment.GetEnvironmentVariable(envKey);
        Environment.SetEnvironmentVariable(envKey, "https://example.invalid/workflow");
        try
        {
            var handler = new StubHttpMessageHandler(HttpStatusCode.Found);
            var svc = new NotificationService(_db, _cfg, _ledger, new HttpClient(handler));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.SendCardAsync(_cfg, "finance", new { type = "message" }));

            handler.NextStatus = HttpStatusCode.Accepted;
            await svc.SendCardAsync(_cfg, "finance", new { type = "message" });
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, prior);
        }
    }

    private sealed class StubHttpMessageHandler(HttpStatusCode initialStatus) : HttpMessageHandler
    {
        public HttpStatusCode NextStatus { get; set; } = initialStatus;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(NextStatus));
    }
}
