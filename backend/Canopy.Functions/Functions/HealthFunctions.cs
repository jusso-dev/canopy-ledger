using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class HealthFunctions
{
    private readonly CanopyConfig _cfg;
    private readonly ILedgerRepository _repository;

    public HealthFunctions(CanopyConfig cfg, ILedgerRepository repository)
    {
        _cfg = cfg;
        _repository = repository;
    }

    [Function("Health")]
    public async Task<IActionResult> Health(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest req,
        CancellationToken ct)
    {
        FunctionHttpHelper.ApplySecurityHeaders(req.HttpContext.Response);
        var healthy = await _repository.CheckHealthAsync(ct);
        var timestamp = LedgerDatabase.NowIso();

        if (healthy)
        {
            return new OkObjectResult(new
            {
                status = "ok",
                database = "ok",
                provider = _repository.ProviderName,
                mode = _cfg.Mode,
                timestamp
            });
        }

        return new ObjectResult(new
        {
            status = "degraded",
            database = "unavailable",
            provider = _repository.ProviderName,
            mode = _cfg.Mode,
            timestamp
        })
        {
            StatusCode = StatusCodes.Status503ServiceUnavailable
        };
    }
}
