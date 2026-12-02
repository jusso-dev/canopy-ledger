using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Observability;
using Xunit;

namespace Canopy.Tests;

public sealed class ObservabilityAndScheduleTests : IDisposable
{
    private readonly string _tempDir;

    public ObservabilityAndScheduleTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-obs-tests-" + Guid.NewGuid().ToString("N"));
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

    private (CanopyConfig Cfg, SqliteLedgerRepository Repo) CreateSqliteRepo(string fileName = "ledger.sqlite")
    {
        var dbPath = Path.Combine(_tempDir, fileName);
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var repo = new SqliteLedgerRepository(dbPath);
        repo.Initialise(cfg);
        return (cfg, repo);
    }

    [Fact]
    public void CanopyTelemetry_RecordScan_EmitsMetrics_WithNormalizedTags_AndNoSecrets()
    {
        var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
        var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();

        using var listener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);

        CanopyTelemetry.RecordScan(12, 42.5, "demo", succeeded: true);
        CanopyTelemetry.RecordScan(0, 15.25, "https://secret.webhook.example/?sig=TOPSECRET", succeeded: false);

        var resourceEvents = longMeasurements.Where(m => m.Name == "canopy.scan.resources").ToList();
        var durationEvents = doubleMeasurements.Where(m => m.Name == "canopy.scan.duration_ms").ToList();

        Assert.Equal(2, resourceEvents.Count);
        Assert.Equal(2, durationEvents.Count);

        Assert.Equal(12, resourceEvents[0].Value);
        Assert.Equal("demo", resourceEvents[0].Tags["canopy.mode"]);
        Assert.Equal("succeeded", resourceEvents[0].Tags["outcome"]);

        Assert.Equal(0, resourceEvents[1].Value);
        Assert.Equal("unknown", resourceEvents[1].Tags["canopy.mode"]);
        Assert.Equal("failed", resourceEvents[1].Tags["outcome"]);

        Assert.Equal(42.5, durationEvents[0].Value, precision: 3);
        Assert.Equal(15.25, durationEvents[1].Value, precision: 3);

        AssertNoSecretLeaks(longMeasurements, doubleMeasurements, []);
    }

    [Fact]
    public void CanopyTelemetry_RecordApplyOutcomes_NormalizesAllStates_AndNeverLeaksSecrets()
    {
        var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
        var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();

        using var listener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);

        var outcomes = new[]
        {
            new ApplyOutcome { ResourceId = "/subs/1/r1", State = "applied" },
            new ApplyOutcome { ResourceId = "/subs/1/r2", State = "already applied" },
            new ApplyOutcome { ResourceId = "/subs/1/r3", State = "drift: preview again" },
            new ApplyOutcome { ResourceId = "/subs/1/r4", State = "skipped: preview unavailable" },
            new ApplyOutcome { ResourceId = "/subs/1/r5", State = "failed: HttpRequestException https://secret/?sig=abc" },
            new ApplyOutcome { ResourceId = "/subs/1/r6", State = "unverified" },
            new ApplyOutcome { ResourceId = "/subs/1/r7", State = "Bearer eyJ-TOPSECRET-TOKEN" }
        };

        CanopyTelemetry.RecordApplyOutcomes(outcomes);

        var applyEvents = longMeasurements.Where(m => m.Name == "canopy.apply.outcome").ToList();
        Assert.Equal(7, applyEvents.Count);

        var countsByOutcome = applyEvents
            .GroupBy(e => e.Tags["outcome"]!)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Value));

        Assert.Equal(1, countsByOutcome["applied"]);
        Assert.Equal(1, countsByOutcome["already_applied"]);
        Assert.Equal(1, countsByOutcome["drift"]);
        Assert.Equal(1, countsByOutcome["skipped"]);
        Assert.Equal(1, countsByOutcome["failed"]);
        Assert.Equal(2, countsByOutcome["unverified"]);

        AssertNoSecretLeaks(longMeasurements, doubleMeasurements, []);
    }

    [Fact]
    public void CanopyTelemetry_RecordNotifyOutcomes_NormalizesAllStates_AndNeverLeaksSecrets()
    {
        var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
        var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();

        using var listener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);

        var results = new[]
        {
            new NotificationResult { WorkloadId = "w1", State = "workflow-accepted" },
            new NotificationResult { WorkloadId = "w2", State = "demo-card" },
            new NotificationResult { WorkloadId = "w3", State = "failed" },
            new NotificationResult { WorkloadId = "w4", State = "https://prod.logic.azure.com/workflows?sig=TOPSECRET" }
        };

        CanopyTelemetry.RecordNotifyOutcomes(results);

        var notifyEvents = longMeasurements.Where(m => m.Name == "canopy.notify.outcome").ToList();
        Assert.Equal(4, notifyEvents.Count);

        var countsByOutcome = notifyEvents
            .GroupBy(e => e.Tags["outcome"]!)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Value));

        Assert.Equal(1, countsByOutcome["workflow_accepted"]);
        Assert.Equal(1, countsByOutcome["demo_card"]);
        Assert.Equal(2, countsByOutcome["failed"]);

        AssertNoSecretLeaks(longMeasurements, doubleMeasurements, []);
    }

    [Fact]
    public void CanopyTelemetry_ActivitySpans_RecordErrorTypeOnly_AndNeverLeakSecrets()
    {
        var activities = new List<Activity>();
        using var activityListener = CreateCanopyActivityListener(activities);

        using (var activity = CanopyTelemetry.StartActivity("canopy.test", trigger: "timer", mode: "azure"))
        {
            Assert.NotNull(activity);
            CanopyTelemetry.RecordError(
                activity,
                new UpstreamAzureException("Bearer eyJ-TOPSECRET https://vault.azure.net/?sig=SECRETVALUE"));
        }

        var recorded = Assert.Single(activities);
        Assert.Equal("canopy.test", recorded.OperationName);
        Assert.Equal("timer", recorded.GetTagItem("canopy.trigger"));
        Assert.Equal("azure", recorded.GetTagItem("canopy.mode"));
        Assert.Equal(nameof(UpstreamAzureException), recorded.GetTagItem("error.type"));
        Assert.Equal(ActivityStatusCode.Error, recorded.Status);
        Assert.Equal(nameof(UpstreamAzureException), recorded.StatusDescription);

        AssertNoSecretLeaks([], [], activities);
    }

    [Fact]
    public async Task ScheduledSyncRunner_RunsScanThenNotify_AndRecordsMetricsAndSpans()
    {
        var (cfg, repo) = CreateSqliteRepo("sync-ok.sqlite");
        using (repo)
        {
            var cloud = new DemoCloudAdapter(repo, cfg);
            var ledger = new LedgerService(repo, cfg);
            var notifications = new NotificationService(repo, cfg, ledger);
            var runner = new ScheduledSyncRunner(ledger, notifications, cloud, cfg);

            var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
            var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();
            var activities = new List<Activity>();

            using var meterListener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);
            using var activityListener = CreateCanopyActivityListener(activities);

            var deliveredTeams = new List<string>();
            Task FakeDeliver(CanopyConfig _, string team, object __, CancellationToken ___)
            {
                deliveredTeams.Add(team);
                return Task.CompletedTask;
            }

            var firstRun = await runner.ExecuteAsync(customDeliver: FakeDeliver);

            Assert.True(firstRun.ScanSucceeded);
            Assert.True(firstRun.NotificationsAttempted);
            Assert.Equal(6, firstRun.ResourcesDiscovered);
            Assert.True(firstRun.ScanDurationMs >= 0);
            Assert.Null(firstRun.ErrorType);
            Assert.False(firstRun.IsTransientConflict);
            Assert.Single(firstRun.NotificationResults);
            Assert.Equal("demo-card", firstRun.NotificationResults[0].State);
            Assert.Single(deliveredTeams);

            // Verify telemetry spans for scheduled_sync, scan, and notify
            Assert.Contains(activities, a => a.OperationName == "canopy.scheduled_sync" && a.Status == ActivityStatusCode.Ok);
            Assert.Contains(activities, a => a.OperationName == "canopy.scan" && a.Status == ActivityStatusCode.Ok);
            Assert.Contains(activities, a => a.OperationName == "canopy.notify" && a.Status == ActivityStatusCode.Ok);

            // Verify telemetry metrics for scan and notify
            Assert.Contains(longMeasurements, m =>
                m.Name == "canopy.scan.resources"
                && m.Value == 6
                && m.Tags["canopy.mode"] == "demo"
                && m.Tags["outcome"] == "succeeded");
            Assert.Contains(doubleMeasurements, m =>
                m.Name == "canopy.scan.duration_ms"
                && m.Value >= 0
                && m.Tags["outcome"] == "succeeded");
            Assert.Contains(longMeasurements, m =>
                m.Name == "canopy.notify.outcome"
                && m.Value == 1
                && m.Tags["outcome"] == "demo_card");

            // Second run rescans cleanly and deduplicates already-sent notifications
            var secondRun = await runner.ExecuteAsync(customDeliver: FakeDeliver);
            Assert.True(secondRun.ScanSucceeded);
            Assert.True(secondRun.NotificationsAttempted);
            Assert.Equal(6, secondRun.ResourcesDiscovered);
            Assert.Empty(secondRun.NotificationResults);
            Assert.Single(deliveredTeams);
        }
    }

    [Fact]
    public async Task ScheduledSyncRunner_SkipsNotify_WhenScanThrowsConflictException()
    {
        var (cfg, repo) = CreateSqliteRepo("sync-conflict.sqlite");
        using (repo)
        {
            var conflictCloud = new ConflictInducingCloudAdapter(repo);
            var ledger = new LedgerService(repo, cfg);
            var notifications = new NotificationService(repo, cfg, ledger);
            var runner = new ScheduledSyncRunner(ledger, notifications, conflictCloud, cfg);

            var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
            var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();
            var activities = new List<Activity>();

            using var meterListener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);
            using var activityListener = CreateCanopyActivityListener(activities);

            var notifyCalled = false;
            Task GuardDeliver(CanopyConfig _, string __, object ___, CancellationToken ____)
            {
                notifyCalled = true;
                return Task.CompletedTask;
            }

            var result = await runner.ExecuteAsync(customDeliver: GuardDeliver);

            Assert.False(result.ScanSucceeded);
            Assert.False(result.NotificationsAttempted);
            Assert.True(result.IsTransientConflict);
            Assert.Equal(nameof(ConflictException), result.ErrorType);
            Assert.Empty(result.NotificationResults);
            Assert.False(notifyCalled);

            Assert.Contains(longMeasurements, m =>
                m.Name == "canopy.scan.resources"
                && m.Value == 0
                && m.Tags["outcome"] == "failed");
            Assert.DoesNotContain(longMeasurements, m => m.Name == "canopy.notify.outcome");
            Assert.DoesNotContain(activities, a => a.OperationName == "canopy.notify");
            Assert.Contains(activities, a =>
                a.OperationName == "canopy.scan"
                && a.Status == ActivityStatusCode.Error
                && Equals(a.GetTagItem("error.type"), nameof(ConflictException)));
            Assert.Contains(activities, a =>
                a.OperationName == "canopy.scheduled_sync"
                && a.Status == ActivityStatusCode.Error
                && Equals(a.GetTagItem("error.type"), nameof(ConflictException)));
        }
    }

    [Fact]
    public async Task ScheduledSyncRunner_SkipsNotify_WhenScanThrowsUpstreamAzureException_WithoutLeakingSecrets()
    {
        var (cfg, repo) = CreateSqliteRepo("sync-upstream.sqlite");
        using (repo)
        {
            var failingCloud = new ThrowingCloudAdapter(
                new UpstreamAzureException("Bearer eyJ-TOPSECRET https://management.azure.com/?sig=SECRET"));
            var ledger = new LedgerService(repo, cfg);
            var notifications = new NotificationService(repo, cfg, ledger);
            var runner = new ScheduledSyncRunner(ledger, notifications, failingCloud, cfg);

            var longMeasurements = new List<(string Name, long Value, Dictionary<string, string?> Tags)>();
            var doubleMeasurements = new List<(string Name, double Value, Dictionary<string, string?> Tags)>();
            var activities = new List<Activity>();

            using var meterListener = CreateCanopyMeterListener(longMeasurements, doubleMeasurements);
            using var activityListener = CreateCanopyActivityListener(activities);

            var notifyCalled = false;
            Task GuardDeliver(CanopyConfig _, string __, object ___, CancellationToken ____)
            {
                notifyCalled = true;
                return Task.CompletedTask;
            }

            var result = await runner.ExecuteAsync(customDeliver: GuardDeliver);

            Assert.False(result.ScanSucceeded);
            Assert.False(result.NotificationsAttempted);
            Assert.False(result.IsTransientConflict);
            Assert.Equal(nameof(UpstreamAzureException), result.ErrorType);
            Assert.Empty(result.NotificationResults);
            Assert.False(notifyCalled);

            Assert.DoesNotContain(activities, a => a.OperationName == "canopy.notify");
            Assert.Contains(activities, a =>
                a.OperationName == "canopy.scan"
                && a.Status == ActivityStatusCode.Error
                && Equals(a.GetTagItem("error.type"), nameof(UpstreamAzureException)));

            AssertNoSecretLeaks(longMeasurements, doubleMeasurements, activities);
        }
    }

    [Fact]
    public async Task Repository_CheckHealthAsync_ReturnsTrueOnValidSqlite_AndFalseOnUnreadablePath()
    {
        var (_, validRepo) = CreateSqliteRepo("health-ok.sqlite");
        using (validRepo)
        {
            Assert.Equal("sqlite", validRepo.ProviderName);
            Assert.True(await validRepo.CheckHealthAsync());
        }

        // Pointing SQLite at a directory instead of a database file cannot be opened as a DB.
        using var directoryRepo = new SqliteLedgerRepository(_tempDir);
        Assert.False(await directoryRepo.CheckHealthAsync());

        // Pointing SQLite at a file whose parent path is an existing regular file fails cleanly.
        var blockingFile = Path.Combine(_tempDir, "not-a-directory");
        await File.WriteAllTextAsync(blockingFile, "content");
        using var impossiblePathRepo = new SqliteLedgerRepository(Path.Combine(blockingFile, "ledger.sqlite"));
        Assert.False(await impossiblePathRepo.CheckHealthAsync());
    }

    private static MeterListener CreateCanopyMeterListener(
        List<(string Name, long Value, Dictionary<string, string?> Tags)> longMeasurements,
        List<(string Name, double Value, Dictionary<string, string?> Tags)> doubleMeasurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == CanopyTelemetry.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var tagMap = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                tagMap[tag.Key] = tag.Value?.ToString();
            }
            longMeasurements.Add((instrument.Name, value, tagMap));
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var tagMap = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                tagMap[tag.Key] = tag.Value?.ToString();
            }
            doubleMeasurements.Add((instrument.Name, value, tagMap));
        });
        listener.Start();
        return listener;
    }

    private static ActivityListener CreateCanopyActivityListener(List<Activity> activities)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CanopyTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static void AssertNoSecretLeaks(
        List<(string Name, long Value, Dictionary<string, string?> Tags)> longMeasurements,
        List<(string Name, double Value, Dictionary<string, string?> Tags)> doubleMeasurements,
        List<Activity> activities)
    {
        string[] forbiddenSubstrings = ["TOPSECRET", "SECRETVALUE", "Bearer ", "https://", "sig="];

        foreach (var (_, _, tags) in longMeasurements)
        {
            foreach (var (k, v) in tags)
            {
                foreach (var forbidden in forbiddenSubstrings)
                {
                    Assert.DoesNotContain(forbidden, k, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(forbidden, v ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        foreach (var (_, _, tags) in doubleMeasurements)
        {
            foreach (var (k, v) in tags)
            {
                foreach (var forbidden in forbiddenSubstrings)
                {
                    Assert.DoesNotContain(forbidden, k, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(forbidden, v ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        foreach (var activity in activities)
        {
            foreach (var forbidden in forbiddenSubstrings)
            {
                Assert.DoesNotContain(forbidden, activity.StatusDescription ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var tag in activity.TagObjects)
            {
                foreach (var forbidden in forbiddenSubstrings)
                {
                    Assert.DoesNotContain(forbidden, tag.Key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(forbidden, tag.Value?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    private sealed class ThrowingCloudAdapter(Exception error) : ICloudAdapter
    {
        public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            throw error;
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromException<Dictionary<string, string>>(error);

        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default) =>
            Task.FromException(error);
    }

    private sealed class ConflictInducingCloudAdapter(ILedgerRepository repo) : ICloudAdapter
    {
        public async IAsyncEnumerable<CloudResource> InventoryAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            // Mutate audit sequence while discovery is in flight so LedgerService.ScanAsync detects a conflict.
            repo.RunInTransaction(tx => tx.WriteAudit("concurrent-actor", "concurrent-write", null, new { ok = true }));
            await Task.Yield();
            yield break;
        }

        public Task<Dictionary<string, string>> GetTagsAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>());

        public Task PatchTagsAsync(string resourceId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
