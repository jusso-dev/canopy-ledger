using System.Diagnostics;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Observability;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class OperationsFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly LedgerService _ledger;
    private readonly NotificationService _notifications;
    private readonly ICloudAdapter _cloud;
    private readonly CanopyConfig _cfg;

    public OperationsFunctions(
        FunctionHttpHelper http,
        LedgerService ledger,
        NotificationService notifications,
        ICloudAdapter cloud,
        CanopyConfig cfg)
    {
        _http = http;
        _ledger = ledger;
        _notifications = notifications;
        _cloud = cloud;
        _cfg = cfg;
    }

    [Function("RunScan")]
    public Task<IActionResult> RunScan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "ops/scan")] HttpRequest req,
        CancellationToken ct) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            using var activity = CanopyTelemetry.StartActivity("canopy.scan", trigger: "http", mode: _cfg.Mode);
            var sw = Stopwatch.StartNew();
            try
            {
                var count = await _ledger.ScanAsync(_cloud, ct);
                sw.Stop();
                CanopyTelemetry.RecordScan(count, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: true);
                activity?.SetTag("canopy.scan.resources", count);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return new OkObjectResult(new
                {
                    resourcesDiscovered = count,
                    scannedAt = LedgerDatabase.NowIso()
                });
            }
            catch (Exception ex)
            {
                sw.Stop();
                CanopyTelemetry.RecordScan(0, sw.Elapsed.TotalMilliseconds, _cfg.Mode, succeeded: false);
                CanopyTelemetry.RecordError(activity, ex);
                throw;
            }
        });

    [Function("RunNotify")]
    public Task<IActionResult> RunNotify(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "ops/notify")] HttpRequest req,
        CancellationToken ct) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            using var activity = CanopyTelemetry.StartActivity("canopy.notify", trigger: "http", mode: _cfg.Mode);
            try
            {
                var results = await _notifications.NotifyAsync(ct: ct);
                CanopyTelemetry.RecordNotifyOutcomes(results);
                activity?.SetTag("canopy.notify.count", results.Count);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return new OkObjectResult(new
                {
                    results,
                    notifiedAt = LedgerDatabase.NowIso()
                });
            }
            catch (Exception ex)
            {
                CanopyTelemetry.RecordError(activity, ex);
                throw;
            }
        });
}
