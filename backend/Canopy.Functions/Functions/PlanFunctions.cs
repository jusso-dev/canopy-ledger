using Canopy.Core.Cloud;
using Canopy.Core.Domain;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class PlanFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly LedgerService _ledger;
    private readonly ICloudAdapter _cloud;

    public PlanFunctions(FunctionHttpHelper http, LedgerService ledger, ICloudAdapter cloud)
    {
        _http = http;
        _ledger = ledger;
        _cloud = cloud;
    }

    [Function("PreviewTagPlan")]
    public Task<IActionResult> PreviewTagPlan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "workloads/{wid}/preview")] HttpRequest req,
        string wid,
        CancellationToken ct) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            _ = _ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
            var plan = await _ledger.CreatePlanAsync(_cloud, wid, actor.Actor, ct);
            return new OkObjectResult(plan);
        });

    [Function("ApplyTagPlan")]
    public Task<IActionResult> ApplyTagPlan(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "plans/{pid}/apply")] HttpRequest req,
        string pid,
        CancellationToken ct) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator)
            {
                throw new ForbiddenException("Operations access required");
            }

            var result = await _ledger.ApplyPlanAsync(_cloud, pid, actor.Actor, ct);
            return new OkObjectResult(result);
        });
}
