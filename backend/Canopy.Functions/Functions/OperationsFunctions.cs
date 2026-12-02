using Canopy.Core.Cloud;
using Canopy.Core.Data;
using Canopy.Core.Domain;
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

    public OperationsFunctions(
        FunctionHttpHelper http,
        LedgerService ledger,
        NotificationService notifications,
        ICloudAdapter cloud)
    {
        _http = http;
        _ledger = ledger;
        _notifications = notifications;
        _cloud = cloud;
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

            var count = await _ledger.ScanAsync(_cloud, ct);
            return new OkObjectResult(new
            {
                resourcesDiscovered = count,
                scannedAt = LedgerDatabase.NowIso()
            });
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

            var results = await _notifications.NotifyAsync(ct: ct);
            return new OkObjectResult(new
            {
                results,
                notifiedAt = LedgerDatabase.NowIso()
            });
        });
}
