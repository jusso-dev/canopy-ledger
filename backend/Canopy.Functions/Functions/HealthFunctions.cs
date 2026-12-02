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

    public HealthFunctions(CanopyConfig cfg)
    {
        _cfg = cfg;
    }

    [Function("Health")]
    public IActionResult Health(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest req)
    {
        FunctionHttpHelper.ApplySecurityHeaders(req.HttpContext.Response);
        return new OkObjectResult(new
        {
            status = "ok",
            mode = _cfg.Mode,
            timestamp = LedgerDatabase.NowIso()
        });
    }
}
