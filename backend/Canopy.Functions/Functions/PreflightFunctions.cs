using Canopy.Core.Domain;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class PreflightFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly PreflightService _preflight;

    public PreflightFunctions(FunctionHttpHelper http, PreflightService preflight)
    {
        _http = http;
        _preflight = preflight;
    }

    [Function("GetPreflightDiagnostics")]
    public Task<IActionResult> GetPreflightDiagnostics(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "ops/preflight")] HttpRequest req,
        CancellationToken ct) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            var report = await _preflight.RunAsync(ct);
            return new OkObjectResult(report);
        });
}
