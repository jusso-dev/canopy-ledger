using System.Diagnostics;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Observability;

namespace Canopy.Core.Domain;

public sealed class ScheduledSyncResult
{
    public bool ScanSucceeded { get; init; }
    public bool NotificationsAttempted { get; init; }
    public int ResourcesDiscovered { get; init; }
    public double ScanDurationMs { get; init; }
    public List<NotificationResult> NotificationResults { get; init; } = new();
    public string? ErrorType { get; init; }
    public bool IsTransientConflict { get; init; }
    public string ExecutedAt { get; init; } = LedgerDatabase.NowIso();
}

public sealed class ScheduledSyncRunner
{
    private readonly LedgerService _ledger;
    private readonly NotificationService _notifications;
    private readonly ICloudAdapter _cloud;
    private readonly CanopyConfig _cfg;

    public ScheduledSyncRunner(
        LedgerService ledger,
        NotificationService notifications,
        ICloudAdapter cloud,
        CanopyConfig cfg)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public async Task<ScheduledSyncResult> ExecuteAsync(
        CancellationToken ct = default,
        CardDeliveryDelegate? customDeliver = null)
    {
        using var syncActivity = CanopyTelemetry.StartActivity(
            "canopy.scheduled_sync",
            trigger: "timer",
            mode: _cfg.Mode);

        var sw = Stopwatch.StartNew();
        int resourcesDiscovered;

        using (var scanActivity = CanopyTelemetry.StartActivity(
            "canopy.scan",
            trigger: "timer",
            mode: _cfg.Mode))
        {
            try
            {
                resourcesDiscovered = await _ledger.ScanAsync(_cloud, ct);
                sw.Stop();
                CanopyTelemetry.RecordScan(resourcesDiscovered, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: true);
                scanActivity?.SetTag("canopy.scan.resources", resourcesDiscovered);
                scanActivity?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                sw.Stop();
                CanopyTelemetry.RecordScan(0, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: false);
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                CanopyTelemetry.RecordScan(0, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: false);
                CanopyTelemetry.RecordError(scanActivity, ex);
                CanopyTelemetry.RecordError(syncActivity, ex);

                return new ScheduledSyncResult
                {
                    ScanSucceeded = false,
                    NotificationsAttempted = false,
                    ResourcesDiscovered = 0,
                    ScanDurationMs = sw.Elapsed.TotalMilliseconds,
                    ErrorType = ex.GetType().Name,
                    IsTransientConflict = ex is ConflictException,
                    ExecutedAt = LedgerDatabase.NowIso()
                };
            }
        }

        List<NotificationResult> notificationResults;
        using (var notifyActivity = CanopyTelemetry.StartActivity(
            "canopy.notify",
            trigger: "timer",
            mode: _cfg.Mode))
        {
            try
            {
                notificationResults = await _notifications.NotifyAsync(customDeliver, ct);
                CanopyTelemetry.RecordNotifyOutcomes(notificationResults);
                notifyActivity?.SetTag("canopy.notify.count", notificationResults.Count);
                notifyActivity?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                CanopyTelemetry.RecordError(notifyActivity, ex);
                CanopyTelemetry.RecordError(syncActivity, ex);

                return new ScheduledSyncResult
                {
                    ScanSucceeded = true,
                    NotificationsAttempted = true,
                    ResourcesDiscovered = resourcesDiscovered,
                    ScanDurationMs = sw.Elapsed.TotalMilliseconds,
                    ErrorType = ex.GetType().Name,
                    IsTransientConflict = false,
                    ExecutedAt = LedgerDatabase.NowIso()
                };
            }
        }

        syncActivity?.SetTag("canopy.scan.resources", resourcesDiscovered);
        syncActivity?.SetTag("canopy.notify.count", notificationResults.Count);
        syncActivity?.SetStatus(ActivityStatusCode.Ok);

        return new ScheduledSyncResult
        {
            ScanSucceeded = true,
            NotificationsAttempted = true,
            ResourcesDiscovered = resourcesDiscovered,
            ScanDurationMs = sw.Elapsed.TotalMilliseconds,
            NotificationResults = notificationResults,
            ExecutedAt = LedgerDatabase.NowIso()
        };
    }
}
