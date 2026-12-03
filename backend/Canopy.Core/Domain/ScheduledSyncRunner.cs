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

public sealed class ScheduledSyncRunner(LedgerService ledger, NotificationService notifications, ICloudAdapter cloud, CanopyConfig cfg)
{
    private readonly LedgerService _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    private readonly NotificationService _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
    private readonly ICloudAdapter _cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));
    private readonly CanopyConfig _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));

    public async Task<ScheduledSyncResult> ExecuteAsync(CancellationToken ct = default, CardDeliveryDelegate? customDeliver = null)
    {
        using var syncActivity = CanopyTelemetry.StartActivity("canopy.scheduled_sync", trigger: "timer", mode: _cfg.Mode);
        var sw = Stopwatch.StartNew();
        int discovered;

        using (var scanAct = CanopyTelemetry.StartActivity("canopy.scan", trigger: "timer", mode: _cfg.Mode))
        {
            try
            {
                discovered = await _ledger.ScanAsync(_cloud, ct);
                sw.Stop();
                CanopyTelemetry.RecordScan(discovered, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: true);
                scanAct?.SetTag("canopy.scan.resources", discovered);
                scanAct?.SetStatus(ActivityStatusCode.Ok);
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
                CanopyTelemetry.RecordError(scanAct, ex);
                CanopyTelemetry.RecordError(syncActivity, ex);
                return new ScheduledSyncResult
                {
                    ScanSucceeded = false, NotificationsAttempted = false,
                    ScanDurationMs = sw.Elapsed.TotalMilliseconds,
                    ErrorType = ex.GetType().Name, IsTransientConflict = ex is ConflictException
                };
            }
        }

        List<NotificationResult> notifResults;
        using (var notifyAct = CanopyTelemetry.StartActivity("canopy.notify", trigger: "timer", mode: _cfg.Mode))
        {
            try
            {
                notifResults = await _notifications.NotifyAsync(customDeliver, ct);
                CanopyTelemetry.RecordNotifyOutcomes(notifResults);
                notifyAct?.SetTag("canopy.notify.count", notifResults.Count);
                notifyAct?.SetStatus(ActivityStatusCode.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                CanopyTelemetry.RecordError(notifyAct, ex);
                CanopyTelemetry.RecordError(syncActivity, ex);
                return new ScheduledSyncResult
                {
                    ScanSucceeded = true, NotificationsAttempted = true,
                    ResourcesDiscovered = discovered, ScanDurationMs = sw.Elapsed.TotalMilliseconds,
                    ErrorType = ex.GetType().Name
                };
            }
        }

        syncActivity?.SetTag("canopy.scan.resources", discovered);
        syncActivity?.SetTag("canopy.notify.count", notifResults.Count);
        syncActivity?.SetStatus(ActivityStatusCode.Ok);
        return new ScheduledSyncResult
        {
            ScanSucceeded = true, NotificationsAttempted = true,
            ResourcesDiscovered = discovered, ScanDurationMs = sw.Elapsed.TotalMilliseconds,
            NotificationResults = notifResults
        };
    }
}
