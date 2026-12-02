using Canopy.Core.Domain;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class AuditFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly LedgerService _ledger;

    public AuditFunctions(FunctionHttpHelper http, LedgerService ledger)
    {
        _http = http;
        _ledger = ledger;
    }

    [Function("GetAuditHistory")]
    public Task<IActionResult> GetAuditHistory(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "audit")] HttpRequest req) =>
        _http.ExecuteAuthenticatedAsync(req, actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            long? before = null;
            if (long.TryParse(req.Query["before"].FirstOrDefault(), out var parsed))
            {
                before = parsed;
            }

            return Task.FromResult<IActionResult>(new OkObjectResult(_ledger.GetAudit(before)));
        });
}
