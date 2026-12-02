using System.Diagnostics;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Canopy.Core.Observability;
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
    private readonly CanopyConfig _cfg;

    public PlanFunctions(
        FunctionHttpHelper http,
        LedgerService ledger,
        ICloudAdapter cloud,
        CanopyConfig cfg)
    {
        _http = http;
        _ledger = ledger;
        _cloud = cloud;
        _cfg = cfg;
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

            using var activity = CanopyTelemetry.StartActivity("canopy.preview", trigger: "http", mode: _cfg.Mode);
            try
            {
                _ = _ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
                var plan = await _ledger.CreatePlanAsync(_cloud, wid, actor.Actor, ct, actor.IsOperator);
                activity?.SetTag("canopy.preview.entries", plan.Entries.Count);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return new OkObjectResult(plan);
            }
            catch (Exception ex)
            {
                CanopyTelemetry.RecordError(activity, ex);
                throw;
            }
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

            using var activity = CanopyTelemetry.StartActivity("canopy.apply", trigger: "http", mode: _cfg.Mode);
            try
            {
                var result = await _ledger.ApplyPlanAsync(_cloud, pid, actor.Actor, ct, actor.IsOperator);
                CanopyTelemetry.RecordApplyOutcomes(result.Results);
                activity?.SetTag("canopy.apply.count", result.Results.Count);
                activity?.SetStatus(ActivityStatusCode.Ok);
                return new OkObjectResult(result);
            }
            catch (Exception ex)
            {
                CanopyTelemetry.RecordError(activity, ex);
                throw;
            }
        });
}
