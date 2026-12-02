using System.Text.Json.Serialization;
using Canopy.Core.Auth;
using Canopy.Core.Config;
using Canopy.Functions.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Canopy.Functions.Functions;

public sealed class SwitchDemoActorRequest
{
    [JsonPropertyName("actor")]
    public string Actor { get; set; } = string.Empty;
}

public sealed class SessionFunctions
{
    private readonly FunctionHttpHelper _http;
    private readonly IdentityService _identity;
    private readonly CanopyConfig _cfg;

    public SessionFunctions(FunctionHttpHelper http, IdentityService identity, CanopyConfig cfg)
    {
        _http = http;
        _identity = identity;
        _cfg = cfg;
    }

    [Function("GetSession")]
    public Task<IActionResult> GetSession(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "session")] HttpRequest req) =>
        _http.ExecuteAuthenticatedAsync(req, actor =>
            Task.FromResult<IActionResult>(new OkObjectResult(_http.BuildSessionPayload(actor))));

    [Function("SwitchDemoActor")]
    public Task<IActionResult> SwitchDemoActor(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "demo/actor")] HttpRequest req) =>
        _http.ExecuteAuthenticatedAsync(req, async _ =>
        {
            var body = await FunctionHttpHelper.ReadJsonAsync<SwitchDemoActorRequest>(req);
            var (cookieValue, csrfToken) = _identity.SwitchDemoActor(body.Actor);
            _http.AppendSessionCookie(req.HttpContext.Response, cookieValue);

            var isOps = _cfg.Operators.Contains(body.Actor, StringComparer.Ordinal);
            var teams = _cfg.Teams
                .Where(kvp => kvp.Value.Members.Contains(body.Actor, StringComparer.Ordinal))
                .Select(kvp => kvp.Key)
                .ToHashSet(StringComparer.Ordinal);

            var updatedActor = new ActorContext
            {
                Actor = body.Actor,
                IsOperator = isOps,
                Teams = teams,
                CsrfToken = csrfToken
            };

            return new OkObjectResult(_http.BuildSessionPayload(updatedActor));
        });
}
