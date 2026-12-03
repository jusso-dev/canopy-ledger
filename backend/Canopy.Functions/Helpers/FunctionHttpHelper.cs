using System.Text.Json;
using Azure;
using Canopy.Core.Auth;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Canopy.Functions.Helpers;

public sealed class FunctionHttpHelper(CanopyConfig cfg, IdentityService identity)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<IActionResult> ExecuteAuthenticatedAsync(HttpRequest req, Func<ActorContext, Task<IActionResult>> handler)
    {
        ApplySecurityHeaders(req.HttpContext.Response);
        try
        {
            var actor = await identity.AuthenticateAsync(
                ResolveHostName(req),
                req.HttpContext.Connection.RemoteIpAddress?.ToString(),
                req.Headers["X-MS-CLIENT-PRINCIPAL"].FirstOrDefault(),
                req.Cookies[IdentityService.SessionCookieName],
                req.Method,
                req.Headers[IdentityService.CsrfHeaderName].FirstOrDefault(),
                req.HttpContext.RequestAborted);

            if (actor.SetSessionCookieValue is not null)
                AppendSessionCookie(req.HttpContext.Response, actor.SetSessionCookieValue);

            return await handler(actor);
        }
        catch (UnauthorizedException ex) { return JsonError(StatusCodes.Status401Unauthorized, ex.Message); }
        catch (ForbiddenException ex) { return JsonError(StatusCodes.Status403Forbidden, ex.Message); }
        catch (NotFoundException ex) { return JsonError(StatusCodes.Status404NotFound, ex.Message); }
        catch (ConflictException ex) { return JsonError(StatusCodes.Status409Conflict, ex.Message); }
        catch (ValidationException ex) { return JsonError(StatusCodes.Status400BadRequest, ex.Message); }
        catch (ArgumentException ex) { return JsonError(StatusCodes.Status400BadRequest, ex.Message); }
        catch (JsonException) { return JsonError(StatusCodes.Status400BadRequest, "Invalid JSON request body"); }
        catch (Exception ex) when (ex is UpstreamAzureException or RequestFailedException or HttpRequestException)
        {
            return JsonError(StatusCodes.Status502BadGateway,
                "Azure could not complete the request. Check the managed identity, scope and service availability.");
        }
    }

    public void AppendSessionCookie(HttpResponse response, string cookieValue) =>
        response.Cookies.Append(IdentityService.SessionCookieName, cookieValue, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = cfg.Mode == "azure", Path = "/", IsEssential = true
        });

    public static void ApplySecurityHeaders(HttpResponse response)
    {
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    public static async Task<T> ReadJsonAsync<T>(HttpRequest req)
    {
        if (req.ContentLength is > 1024 * 1024) throw new ValidationException("Request body exceeds 1 MB limit");
        using var reader = new StreamReader(req.Body);
        var body = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body)) throw new ValidationException("Request body is required");
        return JsonSerializer.Deserialize<T>(body, JsonOptions) ?? throw new ValidationException("Request body could not be parsed");
    }

    public object BuildSessionPayload(ActorContext actor) => new
    {
        mode = cfg.Mode,
        actor = actor.Actor,
        displayName = actor.DisplayName,
        userPrincipalName = actor.UserPrincipalName,
        isOperator = actor.IsOperator,
        teams = actor.Teams.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        csrfToken = actor.CsrfToken,
        config = new
        {
            reviewDays = cfg.ReviewDays,
            tagKeys = new { owner = cfg.TagKeys.Owner, classification = cfg.TagKeys.Classification, criticality = cfg.TagKeys.Criticality },
            teams = cfg.Teams.ToDictionary(k => k.Key, k => new { name = k.Value.Name, contact = k.Value.Contact }),
            classification = cfg.Classification,
            criticality = cfg.Criticality
        },
        demoActors = cfg.Mode == "demo"
            ? cfg.Operators.Select(op => (object)new { id = op, label = "Operations", role = "operator" })
                .Concat(cfg.Teams.SelectMany(kvp => kvp.Value.Members.Select(m => (object)new { id = m, label = $"{kvp.Value.Name} reviewer", role = "reviewer", team = kvp.Key })))
                .ToArray()
            : Array.Empty<object>()
    };

    private static string? ResolveHostName(HttpRequest req)
    {
        var fwd = req.Headers["X-Forwarded-Host"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(fwd)) return req.Host.Host;
        var first = fwd.Split(',')[0].Trim();
        var colon = first.LastIndexOf(':');
        return colon > 0 && !first.EndsWith(']') ? first[..colon] : first;
    }

    private static IActionResult JsonError(int statusCode, string message) =>
        new ObjectResult(new { error = message }) { StatusCode = statusCode };
}
