using System.Diagnostics;
using System.Diagnostics.Metrics;
using Canopy.Core.Domain;

namespace Canopy.Core.Observability;

public static class CanopyTelemetry
{
    public const string SourceName = "Canopy.Ledger";
    public const string MeterName = "Canopy.Ledger";
    public const string Version = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(SourceName, Version);
    public static readonly Meter Meter = new(MeterName, Version);

    public static readonly Histogram<long> ScanResourcesHistogram = Meter.CreateHistogram<long>(
        "canopy.scan.resources", "{resources}", "Number of resources discovered per inventory scan.");
    public static readonly Histogram<double> ScanDurationMsHistogram = Meter.CreateHistogram<double>(
        "canopy.scan.duration_ms", "ms", "Duration of inventory scan operations in milliseconds.");
    public static readonly Counter<long> ApplyOutcomeCounter = Meter.CreateCounter<long>(
        "canopy.apply.outcome", "{resources}", "Count of tag plan apply outcomes grouped by normalized result state.");
    public static readonly Counter<long> NotifyOutcomeCounter = Meter.CreateCounter<long>(
        "canopy.notify.outcome", "{notifications}", "Count of notification delivery outcomes grouped by normalized result state.");

    public static Activity? StartActivity(string operationName, string? trigger = null, string? mode = null)
    {
        var activity = ActivitySource.StartActivity(operationName, ActivityKind.Internal);
        if (activity is null) return null;
        if (trigger is not null) activity.SetTag("canopy.trigger", NormalizeTrigger(trigger));
        if (mode is not null) activity.SetTag("canopy.mode", NormalizeMode(mode));
        return activity;
    }

    public static void RecordError(Activity? activity, Exception exception)
    {
        if (activity is null) return;
        var errorType = exception.GetType().Name;
        activity.SetTag("error.type", errorType);
        activity.SetStatus(ActivityStatusCode.Error, errorType);
    }

    public static void RecordScan(int resourceCount, double durationMs, string mode, bool succeeded)
    {
        var tags = new TagList { { "canopy.mode", NormalizeMode(mode) }, { "outcome", succeeded ? "succeeded" : "failed" } };
        ScanResourcesHistogram.Record(Math.Max(0L, resourceCount), tags);
        ScanDurationMsHistogram.Record(double.IsFinite(durationMs) && durationMs >= 0 ? durationMs : 0.0, tags);
    }

    public static void RecordApplyOutcomes(IEnumerable<ApplyOutcome>? outcomes)
    {
        if (outcomes is null) return;
        foreach (var o in outcomes)
            ApplyOutcomeCounter.Add(1, new KeyValuePair<string, object?>("outcome", NormalizeApplyOutcome(o?.State)));
    }

    public static void RecordNotifyOutcomes(IEnumerable<NotificationResult>? results)
    {
        if (results is null) return;
        foreach (var r in results)
            NotifyOutcomeCounter.Add(1, new KeyValuePair<string, object?>("outcome", NormalizeNotifyOutcome(r?.State)));
    }

    public static string NormalizeApplyOutcome(string? state)
    {
        var t = state?.Trim();
        if (string.IsNullOrEmpty(t)) return "unverified";
        if (t.Equals("applied", StringComparison.OrdinalIgnoreCase)) return "applied";
        if (t.Equals("already applied", StringComparison.OrdinalIgnoreCase) || t.Equals("already_applied", StringComparison.OrdinalIgnoreCase)) return "already_applied";
        if (t.StartsWith("drift", StringComparison.OrdinalIgnoreCase)) return "drift";
        if (t.StartsWith("skipped", StringComparison.OrdinalIgnoreCase)) return "skipped";
        if (t.StartsWith("failed", StringComparison.OrdinalIgnoreCase)) return "failed";
        return "unverified";
    }

    // INV-N3 fix: preserve all successful NotificationService outcomes (initial, reminder, escalation) instead of mapping reminders/escalations to "failed".
    public static string NormalizeNotifyOutcome(string? state) => state?.Trim().ToLowerInvariant() switch
    {
        "workflow-accepted" or "workflow_accepted" => "workflow_accepted",
        "demo-card" or "demo_card" => "demo_card",
        "reminder-accepted" or "reminder_accepted" => "reminder_accepted",
        "demo-reminder" or "demo_reminder" => "demo_reminder",
        "escalation-accepted" or "escalation_accepted" => "escalation_accepted",
        "demo-escalation" or "demo_escalation" => "demo_escalation",
        _ => "failed"
    };

    public static string NormalizeMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "demo" => "demo",
        "azure" => "azure",
        _ => "unknown"
    };

    public static string NormalizeTrigger(string? trigger) => trigger?.ToLowerInvariant() switch
    {
        "http" => "http",
        "timer" => "timer",
        "startup" => "startup",
        _ => "unknown"
    };
}
