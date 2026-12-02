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
        name: "canopy.scan.resources",
        unit: "{resources}",
        description: "Number of resources discovered per inventory scan.");

    public static readonly Histogram<double> ScanDurationMsHistogram = Meter.CreateHistogram<double>(
        name: "canopy.scan.duration_ms",
        unit: "ms",
        description: "Duration of inventory scan operations in milliseconds.");

    public static readonly Counter<long> ApplyOutcomeCounter = Meter.CreateCounter<long>(
        name: "canopy.apply.outcome",
        unit: "{resources}",
        description: "Count of tag plan apply outcomes grouped by normalized result state.");

    public static readonly Counter<long> NotifyOutcomeCounter = Meter.CreateCounter<long>(
        name: "canopy.notify.outcome",
        unit: "{notifications}",
        description: "Count of notification delivery outcomes grouped by normalized result state.");

    public static Activity? StartActivity(string operationName, string? trigger = null, string? mode = null)
    {
        var activity = ActivitySource.StartActivity(operationName, ActivityKind.Internal);
        if (activity is null)
        {
            return null;
        }

        if (trigger is not null)
        {
            activity.SetTag("canopy.trigger", NormalizeTrigger(trigger));
        }

        if (mode is not null)
        {
            activity.SetTag("canopy.mode", NormalizeMode(mode));
        }

        return activity;
    }

    public static void RecordError(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        // Only attach the exception type name; never attach exception messages, stack traces, URLs, or secrets.
        var errorType = exception.GetType().Name;
        activity.SetTag("error.type", errorType);
        activity.SetStatus(ActivityStatusCode.Error, errorType);
    }

    public static void RecordScan(int resourceCount, double durationMs, string mode, bool succeeded)
    {
        var safeCount = resourceCount < 0 ? 0L : resourceCount;
        var safeDuration = double.IsNaN(durationMs) || double.IsInfinity(durationMs) || durationMs < 0
            ? 0.0
            : durationMs;
        var normalizedMode = NormalizeMode(mode);
        var outcome = succeeded ? "succeeded" : "failed";

        var tags = new TagList
        {
            { "canopy.mode", normalizedMode },
            { "outcome", outcome }
        };

        ScanResourcesHistogram.Record(safeCount, tags);
        ScanDurationMsHistogram.Record(safeDuration, tags);
    }

    public static void RecordApplyOutcomes(IEnumerable<ApplyOutcome>? outcomes)
    {
        if (outcomes is null)
        {
            return;
        }

        foreach (var outcome in outcomes)
        {
            var normalized = NormalizeApplyOutcome(outcome?.State);
            ApplyOutcomeCounter.Add(1, new KeyValuePair<string, object?>("outcome", normalized));
        }
    }

    public static void RecordNotifyOutcomes(IEnumerable<NotificationResult>? results)
    {
        if (results is null)
        {
            return;
        }

        foreach (var result in results)
        {
            var normalized = NormalizeNotifyOutcome(result?.State);
            NotifyOutcomeCounter.Add(1, new KeyValuePair<string, object?>("outcome", normalized));
        }
    }

    public static string NormalizeApplyOutcome(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return "unverified";
        }

        var trimmed = state.Trim();
        if (string.Equals(trimmed, "applied", StringComparison.OrdinalIgnoreCase))
        {
            return "applied";
        }

        if (string.Equals(trimmed, "already applied", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "already_applied", StringComparison.OrdinalIgnoreCase))
        {
            return "already_applied";
        }

        if (trimmed.StartsWith("drift", StringComparison.OrdinalIgnoreCase))
        {
            return "drift";
        }

        if (trimmed.StartsWith("skipped", StringComparison.OrdinalIgnoreCase))
        {
            return "skipped";
        }

        if (trimmed.StartsWith("failed", StringComparison.OrdinalIgnoreCase))
        {
            return "failed";
        }

        if (string.Equals(trimmed, "unverified", StringComparison.OrdinalIgnoreCase))
        {
            return "unverified";
        }

        return "unverified";
    }

    public static string NormalizeNotifyOutcome(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return "failed";
        }

        var trimmed = state.Trim();
        if (string.Equals(trimmed, "workflow-accepted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "workflow_accepted", StringComparison.OrdinalIgnoreCase))
        {
            return "workflow_accepted";
        }

        if (string.Equals(trimmed, "demo-card", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "demo_card", StringComparison.OrdinalIgnoreCase))
        {
            return "demo_card";
        }

        return "failed";
    }

    public static string NormalizeMode(string? mode)
    {
        if (string.Equals(mode, "demo", StringComparison.OrdinalIgnoreCase))
        {
            return "demo";
        }

        if (string.Equals(mode, "azure", StringComparison.OrdinalIgnoreCase))
        {
            return "azure";
        }

        return "unknown";
    }

    public static string NormalizeTrigger(string? trigger)
    {
        if (string.Equals(trigger, "http", StringComparison.OrdinalIgnoreCase))
        {
            return "http";
        }

        if (string.Equals(trigger, "timer", StringComparison.OrdinalIgnoreCase))
        {
            return "timer";
        }

        if (string.Equals(trigger, "startup", StringComparison.OrdinalIgnoreCase))
        {
            return "startup";
        }

        return "unknown";
    }
}
