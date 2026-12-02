using Canopy.Core.Domain;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class WorkloadFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly LedgerService _ledger;

    public WorkloadFunctions(FunctionHttpHelper http, LedgerService ledger)
    {
        _http = http;
        _ledger = ledger;
    }

    [Function("ListWorkloads")]
    public Task<IActionResult> ListWorkloads(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "workloads")] HttpRequest req) =>
        _http.ExecuteAuthenticatedAsync(req, actor =>
        {
            var query = req.Query["q"].FirstOrDefault();
            var queue = req.Query["queue"].FirstOrDefault();
            var response = _ledger.ListWorkloads(actor.IsOperator, actor.Teams, query, queue);
            return Task.FromResult<IActionResult>(new OkObjectResult(response));
        });

    [Function("GetWorkload")]
    public Task<IActionResult> GetWorkload(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "workloads/{wid}")] HttpRequest req,
        string wid) =>
        _http.ExecuteAuthenticatedAsync(req, actor =>
        {
            var workload = _ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
            return Task.FromResult<IActionResult>(new OkObjectResult(workload));
        });

    [Function("ReviewWorkload")]
    public Task<IActionResult> ReviewWorkload(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "workloads/{wid}/review")] HttpRequest req,
        string wid) =>
        _http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            var current = _ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
            var body = await FunctionHttpHelper.ReadJsonAsync<ReviewRequest>(req);
            var team = body.Action == "redirect" ? body.Team : current.Assigned;

            var updated = _ledger.Decide(
                wid,
                actor.Actor,
                body.Revision,
                body.Action,
                team,
                body.Classification,
                body.Criticality,
                body.Exclude,
                actor.Teams,
                actor.IsOperator);

            return new OkObjectResult(updated);
        });
}
