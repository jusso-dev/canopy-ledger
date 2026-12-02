using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class LedgerServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CanopyConfig _cfg;
    private readonly LedgerDatabase _db;
    private readonly DemoCloudAdapter _cloud;
    private readonly LedgerService _ledger;
    private readonly string _payrollId;

    public LedgerServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "ledger.sqlite");

        _cfg = SettingsLoader.Load("demo", null, dbPath);
        _db = new LedgerDatabase(dbPath);
        _db.Initialise(_cfg);
        _cloud = new DemoCloudAdapter(_db, _cfg);
        _ledger = new LedgerService(_db, _cfg);
        _ledger.ScanAsync(_cloud).GetAwaiter().GetResult();
        _payrollId = WidFor("Payroll");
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

    private string WidFor(string name)
    {
        using var conn = _db.Connect();
        return LedgerDatabase.ExecuteScalar<string>(conn, "SELECT id FROM workloads WHERE name=$name", ("$name", name))!;
    }

    private WorkloadView ConfirmPayroll(
        string classification = "confidential",
        string criticality = "high",
        IEnumerable<string>? exclude = null)
    {
        var w = _ledger.GetWorkload(_payrollId);
        return _ledger.Decide(
            _payrollId,
            "demo-reviewer",
            w.Revision,
            "confirm",
            "finance",
            classification,
            criticality,
            exclude);
    }

    [Fact]
    public void Inventory_Search_Conflict_And_Unknown()
    {
        var payroll = _ledger.GetWorkload(_payrollId);
        Assert.InRange(payroll.Revision, 1L, 9007199254740991L);
        Assert.Equal(3, payroll.Members.Count);
        Assert.Equal(new Dictionary<string, int> { ["finance"] = 2 }, payroll.Evidence["owner"]);

        var searchHit = _ledger.ListWorkloads(true, new HashSet<string>(), "PAYROLL-WEB");
        Assert.Single(searchHit.Items);
        Assert.Equal("Payroll", searchHit.Items[0].Name);

        var searchMiss = _ledger.ListWorkloads(true, new HashSet<string>(), "nothing");
        Assert.Empty(searchMiss.Items);

        Assert.Equal("Conflicting answers", _ledger.GetWorkload(WidFor("Reporting")).Status);
        Assert.Null(_ledger.GetWorkload(WidFor("Archive")).Assigned);

        var postures = payroll.Members.Select(m => m.Posture).ToHashSet();
        Assert.Contains("Enabled", postures);
        Assert.Contains("Disabled", postures);
        Assert.Contains("Unknown", postures);
    }

    [Fact]
    public async Task Partial_Or_Corrupt_Scan_Preserves_Snapshot()
    {
        var first = await FirstDemoResourceAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _ledger.ScanAsync(new StubCloudAdapter(InterruptedStream(first))));
        Assert.Equal(3, _ledger.GetWorkload(_payrollId).Members.Count);

        await Assert.ThrowsAsync<ValidationException>(() =>
            _ledger.ScanAsync(new StubCloudAdapter(AsyncSeq(first, first))));
        Assert.Equal(3, _ledger.GetWorkload(_payrollId).Members.Count);
    }

    [Fact]
    public async Task Separate_Subscription_And_Material_Change_Invalidates_Confirmation()
    {
        ConfirmPayroll();
        var rows = new List<CloudResource>();
        await foreach (var r in _cloud.InventoryAsync())
        {
            rows.Add(r);
        }

        var sub2 = "22222222-2222-4222-8222-222222222222";
        _cfg.Subscriptions.Add(sub2);

        var moved = new CloudResource
        {
            Id = rows[0].Id.Replace(rows[0].SubscriptionId, sub2, StringComparison.OrdinalIgnoreCase),
            Name = rows[0].Name,
            Type = rows[0].Type,
            ResourceGroup = rows[0].ResourceGroup,
            SubscriptionId = sub2,
            Tags = rows[0].Tags,
            PublicNetworkAccess = rows[0].PublicNetworkAccess
        };

        await _ledger.ScanAsync(new StubCloudAdapter(AsyncSeq([.. rows.Skip(1), moved])));

        using var conn = _db.Connect();
        var payrollCount = LedgerDatabase.ExecuteScalar<long>(conn, "SELECT count(*) FROM workloads WHERE name='Payroll'");
        Assert.Equal(2, payrollCount);
        Assert.Null(_ledger.GetWorkload(_payrollId).Confirmed);
    }

    [Fact]
    public void Routing_Access_Revision_And_Membership_Guards()
    {
        var oldRev = _ledger.GetWorkload(_payrollId).Revision;

        Assert.Throws<ForbiddenException>(() =>
            _ledger.Decide(_payrollId, "demo-platform", oldRev, "confirm", "finance"));

        _ledger.Decide(_payrollId, "demo-reviewer", oldRev, "redirect", "platform");

        Assert.Throws<ForbiddenException>(() => ConfirmPayroll());

        Assert.Throws<ConflictException>(() =>
            _ledger.Decide(_payrollId, "demo-platform", oldRev, "confirm", "platform", "internal", "low"));

        var currentRev = _ledger.GetWorkload(_payrollId).Revision;
        Assert.Throws<ValidationException>(() =>
            _ledger.Decide(_payrollId, "demo-platform", currentRev, "confirm", "platform", "internal", "low", ["wrong"]));
    }

    [Fact]
    public async Task Unknown_Exclusion_And_Expiry()
    {
        var omitted = _ledger.GetWorkload(_payrollId).Members[0].Id;
        ConfirmPayroll(classification: "unknown", exclude: [omitted]);

        var plan = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        Assert.All(plan.Entries, e =>
        {
            Assert.NotEqual(omitted, e.Id);
            Assert.DoesNotContain("dataClassification", e.Changes!.Keys);
        });

        using (var conn = _db.Connect())
        {
            var expired = DateTimeOffset.UtcNow.AddDays(-91).ToString("yyyy-MM-ddTHH:mm:ss+00:00");
            LedgerDatabase.ExecuteNonQuery(
                conn,
                "UPDATE workloads SET confirmed=$c WHERE id=$id",
                ("$c", expired),
                ("$id", _payrollId));
        }

        Assert.Equal("Review overdue", _ledger.GetWorkload(_payrollId).Status);
        await Assert.ThrowsAsync<ConflictException>(() => _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops"));
    }

    [Fact]
    public async Task Tag_Guard_Drift_Replay_And_Persistence()
    {
        await Assert.ThrowsAsync<ConflictException>(() => _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops"));

        ConfirmPayroll();
        var plan1 = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        var rid = plan1.Entries[0].Id;

        await _cloud.PatchTagsAsync(rid, new Dictionary<string, string> { ["businessCriticality"] = "low" });
        var driftResult = await _ledger.ApplyPlanAsync(_cloud, plan1.PlanId, "demo-ops");
        Assert.Equal("drift: preview again", driftResult.Results[0].State);

        var plan2 = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        var applied = await _ledger.ApplyPlanAsync(_cloud, plan2.PlanId, "demo-ops");
        Assert.Equal("applied", applied.Results[0].State);

        var replayed = await _ledger.ApplyPlanAsync(_cloud, plan2.PlanId, "demo-ops");
        Assert.Equal("already applied", replayed.Results[0].State);

        var liveTags = await _cloud.GetTagsAsync(rid);
        Assert.Equal("operations", TagHelpers.GetTag(liveTags, "costCentre"));

        await _ledger.ScanAsync(_cloud);
        Assert.Equal("Confirmed", _ledger.GetWorkload(_payrollId).Status);

        var audit = _ledger.GetAudit();
        Assert.Contains(audit.Rows, r => r.Event == "apply" && r.Actor == "demo-ops");
    }

    [Fact]
    public async Task Partial_Failure_Retains_Successes_And_Is_Retryable()
    {
        ConfirmPayroll(criticality: "low");
        var plan = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        Assert.Equal(3, plan.Entries.Count);

        var flakyId = plan.Entries[1].Id;
        var flakyCloud = new InterceptingCloudAdapter(_cloud, onPatch: (rid, changes) =>
        {
            if (rid == flakyId)
            {
                throw new InvalidOperationException("synthetic");
            }
            return _cloud.PatchTagsAsync(rid, changes);
        });

        var firstPass = await _ledger.ApplyPlanAsync(flakyCloud, plan.PlanId, "demo-ops");
        Assert.Equal(
            new[] { "applied", "failed: InvalidOperationException", "applied" },
            firstPass.Results.Select(r => r.State).ToArray());

        var retryPass = await _ledger.ApplyPlanAsync(_cloud, plan.PlanId, "demo-ops");
        Assert.Equal(
            new[] { "already applied", "applied", "already applied" },
            retryPass.Results.Select(r => r.State).ToArray());
    }

    [Fact]
    public async Task Unreadable_Preview_Skips_Only_One_Resource()
    {
        ConfirmPayroll(criticality: "low");
        var blocked = _ledger.GetWorkload(_payrollId).Members[0].Id;

        var filteredCloud = new InterceptingCloudAdapter(_cloud, onGetTags: rid =>
        {
            if (rid == blocked)
            {
                throw new InvalidOperationException("not taggable");
            }
            return _cloud.GetTagsAsync(rid);
        });

        var plan = await _ledger.CreatePlanAsync(filteredCloud, _payrollId, "demo-ops");
        Assert.Equal("InvalidOperationException", plan.Entries[0].Unavailable);

        var applied = await _ledger.ApplyPlanAsync(_cloud, plan.PlanId, "demo-ops");
        Assert.Equal(
            new[] { "skipped: preview unavailable", "applied", "applied" },
            applied.Results.Select(r => r.State).ToArray());
    }

    [Fact]
    public async Task Previews_Expire_And_Reject_Changed_Reviews()
    {
        ConfirmPayroll();
        var plan1 = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        using (var conn = _db.Connect())
        {
            LedgerDatabase.ExecuteNonQuery(conn, "UPDATE plans SET created='2000-01-01T00:00:00+00:00'");
        }
        await Assert.ThrowsAsync<ConflictException>(() => _ledger.ApplyPlanAsync(_cloud, plan1.PlanId, "demo-ops"));

        var plan2 = await _ledger.CreatePlanAsync(_cloud, _payrollId, "demo-ops");
        ConfirmPayroll();
        await Assert.ThrowsAsync<ConflictException>(() => _ledger.ApplyPlanAsync(_cloud, plan2.PlanId, "demo-ops"));
    }

    [Fact]
    public async Task Concurrent_Change_During_Scan_Throws_Conflict_And_Preserves_Confirmation()
    {
        async IAsyncEnumerable<CloudResource> ChangingStream()
        {
            await foreach (var r in _cloud.InventoryAsync())
            {
                yield return r;
            }
            ConfirmPayroll();
        }

        await Assert.ThrowsAsync<ConflictException>(() =>
            _ledger.ScanAsync(new StubCloudAdapter(ChangingStream())));
        Assert.Equal("Confirmed", _ledger.GetWorkload(_payrollId).Status);
    }

    private async Task<CloudResource> FirstDemoResourceAsync()
    {
        await foreach (var r in _cloud.InventoryAsync())
        {
            return r;
        }
        throw new InvalidOperationException("No demo resources");
    }

    private static async IAsyncEnumerable<CloudResource> InterruptedStream(CloudResource first)
    {
        yield return first;
        await Task.Yield();
        throw new InvalidOperationException("interrupted");
    }

    private static async IAsyncEnumerable<CloudResource> AsyncSeq(params CloudResource[] items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }

    private sealed class StubCloudAdapter(IAsyncEnumerable<CloudResource> stream) : ICloudAdapter
    {
        public IAsyncEnumerable<CloudResource> InventoryAsync(CancellationToken ct = default) => stream;
        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());
        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class InterceptingCloudAdapter(
        ICloudAdapter inner,
        Func<string, Task<Dictionary<string, string>>>? onGetTags = null,
        Func<string, IReadOnlyDictionary<string, string>, Task>? onPatch = null) : ICloudAdapter
    {
        public IAsyncEnumerable<CloudResource> InventoryAsync(CancellationToken ct = default) => inner.InventoryAsync(ct);

        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) =>
            onGetTags is not null ? onGetTags(resourceId) : inner.GetTagsAsync(resourceId, ct);

        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> changes, CancellationToken ct = default) =>
            onPatch is not null ? onPatch(resourceId, changes) : inner.PatchTagsAsync(resourceId, changes, ct);
    }
}
