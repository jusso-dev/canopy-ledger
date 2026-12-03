using Canopy.Core.Domain;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class ThreatLandscapeFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly LedgerService _ledger;

    public ThreatLandscapeFunctions(FunctionHttpHelper http, LedgerService ledger)
    {
        _http = http;
        _ledger = ledger;
    }

    /// <summary>
    /// Compute catalogue, runtime versions with end-of-life status, known CVEs and network exposure.
    /// Operators see the whole estate; team reviewers see only workloads assigned to their teams.
    /// </summary>
    [Function("GetThreatLandscape")]
    public Task<IActionResult> GetThreatLandscape(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "threats")] HttpRequest req) =>
        _http.ExecuteAuthenticatedAsync(req, actor =>
            Task.FromResult<IActionResult>(new OkObjectResult(
                _ledger.GetThreatLandscape(actor.IsOperator, actor.Teams))));
}
