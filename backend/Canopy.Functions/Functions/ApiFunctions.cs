using System.Diagnostics;
using System.Text.Json.Serialization;
using Canopy.Core.Auth;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Canopy.Core.Observability;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Canopy.Functions.Functions;

public sealed class SwitchDemoActorRequest
{
    [JsonPropertyName("actor")] public string Actor { get; set; } = string.Empty;
}

public sealed class ApiFunctions(
    FunctionHttpHelper http, LedgerService ledger, NotificationService notifications, PreflightService preflight,
    IdentityService identity, ICloudAdapter cloud, ILedgerRepository repository, CanopyConfig cfg)
{
    private Task<IActionResult> OpsAsync(HttpRequest req, string span, Func<ActorContext, Activity?, Task<IActionResult>> fn) =>
        http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator) throw new ForbiddenException("Operations access required");
            using var act = CanopyTelemetry.StartActivity(span, "http", cfg.Mode);
            try { var res = await fn(actor, act); act?.SetStatus(ActivityStatusCode.Ok); return res; }
            catch (Exception ex) { CanopyTelemetry.RecordError(act, ex); throw; }
        });

    [Function("Health")]
    public async Task<IActionResult> Health([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "health")] HttpRequest req, CancellationToken ct)
    {
        FunctionHttpHelper.ApplySecurityHeaders(req.HttpContext.Response);
        var ok = await repository.CheckHealthAsync(ct);
        var body = new { status = ok ? "ok" : "degraded", database = ok ? "ok" : "unavailable", provider = repository.ProviderName, mode = cfg.Mode, timestamp = LedgerDatabase.NowIso() };
        return ok ? new OkObjectResult(body) : new ObjectResult(body) { StatusCode = StatusCodes.Status503ServiceUnavailable };
    }

    [Function("GetSession")]
    public Task<IActionResult> GetSession([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "session")] HttpRequest req) =>
        http.ExecuteAuthenticatedAsync(req, actor => Task.FromResult<IActionResult>(new OkObjectResult(http.BuildSessionPayload(actor))));

    [Function("SwitchDemoActor")]
    public Task<IActionResult> SwitchDemoActor([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "demo/actor")] HttpRequest req) =>
        http.ExecuteAuthenticatedAsync(req, async _ =>
        {
            var body = await FunctionHttpHelper.ReadJsonAsync<SwitchDemoActorRequest>(req);
            var (cookie, csrf) = identity.SwitchDemoActor(body.Actor);
            http.AppendSessionCookie(req.HttpContext.Response, cookie);
            var (isOps, teams) = await identity.ResolveRolesAsync(body.Actor, req.HttpContext.RequestAborted);
            return new OkObjectResult(http.BuildSessionPayload(new ActorContext { Actor = body.Actor, IsOperator = isOps, Teams = teams, CsrfToken = csrf }));
        });

    [Function("ListWorkloads")]
    public Task<IActionResult> ListWorkloads([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "workloads")] HttpRequest req) =>
        http.ExecuteAuthenticatedAsync(req, actor => Task.FromResult<IActionResult>(new OkObjectResult(
            ledger.ListWorkloads(actor.IsOperator, actor.Teams, req.Query["q"].FirstOrDefault(), req.Query["queue"].FirstOrDefault()))));

    [Function("GetWorkload")]
    public Task<IActionResult> GetWorkload([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "workloads/{wid}")] HttpRequest req, string wid) =>
        http.ExecuteAuthenticatedAsync(req, actor => Task.FromResult<IActionResult>(new OkObjectResult(ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams))));

    [Function("ReviewWorkload")]
    public Task<IActionResult> ReviewWorkload([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "workloads/{wid}/review")] HttpRequest req, string wid) =>
        http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            var current = ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
            var body = await FunctionHttpHelper.ReadJsonAsync<ReviewRequest>(req);
            return new OkObjectResult(ledger.Decide(wid, actor.Actor, body.Revision, body.Action, body.Action == "redirect" ? body.Team : current.Assigned,
                body.Classification, body.Criticality, body.Exclude, actor.Teams, actor.IsOperator));
        });

    [Function("GetThreatLandscape")]
    public Task<IActionResult> GetThreatLandscape([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "threats")] HttpRequest req) =>
        http.ExecuteAuthenticatedAsync(req, actor => Task.FromResult<IActionResult>(new OkObjectResult(ledger.GetThreatLandscape(actor.IsOperator, actor.Teams))));

    [Function("GetAuditHistory")]
    public Task<IActionResult> GetAuditHistory([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "audit")] HttpRequest req) =>
        http.ExecuteAuthenticatedAsync(req, actor =>
        {
            if (!actor.IsOperator) throw new ForbiddenException("Operations access required");
            return Task.FromResult<IActionResult>(new OkObjectResult(ledger.GetAudit(long.TryParse(req.Query["before"].FirstOrDefault(), out var p) ? p : null)));
        });

    [Function("GetPreflightDiagnostics")]
    public Task<IActionResult> GetPreflightDiagnostics([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "ops/preflight")] HttpRequest req, CancellationToken ct) =>
        http.ExecuteAuthenticatedAsync(req, async actor =>
        {
            if (!actor.IsOperator) throw new ForbiddenException("Operations access required");
            return new OkObjectResult(await preflight.RunAsync(ct));
        });

    [Function("RunScan")]
    public Task<IActionResult> RunScan([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "ops/scan")] HttpRequest req, CancellationToken ct) =>
        OpsAsync(req, "canopy.scan", async (_, act) =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var count = await ledger.ScanAsync(cloud, ct);
                sw.Stop();
                CanopyTelemetry.RecordScan(count, sw.Elapsed.TotalMilliseconds, cfg.Mode, succeeded: true);
                act?.SetTag("canopy.scan.resources", count);
                return new OkObjectResult(new { resourcesDiscovered = count, scannedAt = LedgerDatabase.NowIso() });
            }
            catch { sw.Stop(); CanopyTelemetry.RecordScan(0, sw.Elapsed.TotalMilliseconds, cfg.Mode, succeeded: false); throw; }
        });

    [Function("RunNotify")]
    public Task<IActionResult> RunNotify([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "ops/notify")] HttpRequest req, CancellationToken ct) =>
        OpsAsync(req, "canopy.notify", async (_, act) =>
        {
            var results = await notifications.NotifyAsync(ct: ct);
            CanopyTelemetry.RecordNotifyOutcomes(results);
            act?.SetTag("canopy.notify.count", results.Count);
            return new OkObjectResult(new { results, notifiedAt = LedgerDatabase.NowIso() });
        });

    [Function("PreviewTagPlan")]
    public Task<IActionResult> PreviewTagPlan([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "workloads/{wid}/preview")] HttpRequest req, string wid, CancellationToken ct) =>
        OpsAsync(req, "canopy.preview", async (actor, act) =>
        {
            _ = ledger.GetScopedWorkload(wid, actor.IsOperator, actor.Teams);
            var plan = await ledger.CreatePlanAsync(cloud, wid, actor.Actor, ct, actor.IsOperator);
            act?.SetTag("canopy.preview.entries", plan.Entries.Count);
            return new OkObjectResult(plan);
        });

    [Function("ApplyTagPlan")]
    public Task<IActionResult> ApplyTagPlan([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "plans/{pid}/apply")] HttpRequest req, string pid, CancellationToken ct) =>
        OpsAsync(req, "canopy.apply", async (actor, act) =>
        {
            var result = await ledger.ApplyPlanAsync(cloud, pid, actor.Actor, ct, actor.IsOperator);
            CanopyTelemetry.RecordApplyOutcomes(result.Results);
            act?.SetTag("canopy.apply.count", result.Results.Count);
            return new OkObjectResult(result);
        });
}

public sealed class ScheduledGovernanceFunctions(ScheduledSyncRunner syncRunner, ILogger<ScheduledGovernanceFunctions> logger)
{
    [Function("ScheduledGovernanceSync")]
    public Task Run([TimerTrigger("%CANOPY_SYNC_CRON%")] TimerInfo timer, CancellationToken ct) => ExecuteSyncAsync(ct);

    public async Task<ScheduledSyncResult> ExecuteSyncAsync(CancellationToken ct = default)
    {
        var r = await syncRunner.ExecuteAsync(ct);
        if (!r.ScanSucceeded && r.IsTransientConflict) logger.LogWarning("Scheduled governance sync skipped notifications after inventory scan conflict ({ErrorType}).", r.ErrorType);
        else if (!r.ScanSucceeded) logger.LogError("Scheduled governance sync failed during inventory scan ({ErrorType}); notifications were skipped.", r.ErrorType);
        else if (r.ErrorType is not null) logger.LogError("Scheduled governance sync scanned {ResourceCount} resources, but notification dispatch failed ({ErrorType}).", r.ResourcesDiscovered, r.ErrorType);
        else logger.LogInformation("Scheduled governance sync completed: {ResourceCount} resources scanned, {NotificationCount} notifications processed.", r.ResourcesDiscovered, r.NotificationResults.Count);
        return r;
    }
}
