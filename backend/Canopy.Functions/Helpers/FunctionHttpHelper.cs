using System.Text.Json;
using Azure;
using Canopy.Core.Auth;
using Canopy.Core.Config;
using Canopy.Core.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Canopy.Functions.Helpers;

public sealed class FunctionHttpHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly CanopyConfig _cfg;
    private readonly IdentityService _identity;

    public FunctionHttpHelper(CanopyConfig cfg, IdentityService identity)
    {
        _cfg = cfg;
        _identity = identity;
    }

    public async Task<IActionResult> ExecuteAuthenticatedAsync(
        HttpRequest req,
        Func<ActorContext, Task<IActionResult>> handler)
    {
        ApplySecurityHeaders(req.HttpContext.Response);

        try
        {
            var hostName = ResolveHostName(req);
            var remoteIp = req.HttpContext.Connection.RemoteIpAddress?.ToString();
            var principalHeader = req.Headers["X-MS-CLIENT-PRINCIPAL"].FirstOrDefault();
            var sessionCookie = req.Cookies[IdentityService.SessionCookieName];
            var csrfHeader = req.Headers[IdentityService.CsrfHeaderName].FirstOrDefault();

            var actor = await _identity.AuthenticateAsync(
                hostName,
                remoteIp,
                principalHeader,
                sessionCookie,
                req.Method,
                csrfHeader,
                req.HttpContext.RequestAborted);

            if (actor.SetSessionCookieValue is not null)
            {
                AppendSessionCookie(req.HttpContext.Response, actor.SetSessionCookieValue);
            }

            return await handler(actor);
        }
        catch (UnauthorizedException ex)
        {
            return JsonError(StatusCodes.Status401Unauthorized, ex.Message);
        }
        catch (ForbiddenException ex)
        {
            return JsonError(StatusCodes.Status403Forbidden, ex.Message);
        }
        catch (NotFoundException ex)
        {
            return JsonError(StatusCodes.Status404NotFound, ex.Message);
        }
        catch (ConflictException ex)
        {
            return JsonError(StatusCodes.Status409Conflict, ex.Message);
        }
        catch (ValidationException ex)
        {
            return JsonError(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return JsonError(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (JsonException)
        {
            return JsonError(StatusCodes.Status400BadRequest, "Invalid JSON request body");
        }
        catch (Exception ex) when (ex is UpstreamAzureException or RequestFailedException or HttpRequestException)
        {
            return JsonError(
                StatusCodes.Status502BadGateway,
                "Azure could not complete the request. Check the managed identity, scope and service availability.");
        }
    }

    public void AppendSessionCookie(HttpResponse response, string cookieValue)
    {
        response.Cookies.Append(
            IdentityService.SessionCookieName,
            cookieValue,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = _cfg.Mode == "azure",
                Path = "/",
                IsEssential = true
            });
    }

    public static void ApplySecurityHeaders(HttpResponse response)
    {
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    public static async Task<T> ReadJsonAsync<T>(HttpRequest req)
    {
        if (req.ContentLength is > 1024 * 1024)
        {
            throw new ValidationException("Request body exceeds 1 MB limit");
        }

        using var reader = new StreamReader(req.Body);
        var body = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new ValidationException("Request body is required");
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new ValidationException("Request body could not be parsed");
    }

    public object BuildSessionPayload(ActorContext actor)
    {
        var demoActors = _cfg.Mode == "demo"
            ? BuildDemoActorsList()
            : Array.Empty<object>();

        return new
        {
            mode = _cfg.Mode,
            actor = actor.Actor,
            displayName = actor.DisplayName,
            userPrincipalName = actor.UserPrincipalName,
            isOperator = actor.IsOperator,
            teams = actor.Teams.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            csrfToken = actor.CsrfToken,
            config = new
            {
                reviewDays = _cfg.ReviewDays,
                tagKeys = new
                {
                    owner = _cfg.TagKeys.Owner,
                    classification = _cfg.TagKeys.Classification,
                    criticality = _cfg.TagKeys.Criticality
                },
                teams = _cfg.Teams.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new
                    {
                        name = kvp.Value.Name,
                        contact = kvp.Value.Contact
                    }),
                classification = _cfg.Classification,
                criticality = _cfg.Criticality
            },
            demoActors
        };
    }

    private object[] BuildDemoActorsList()
    {
        var list = new List<object>();
        foreach (var op in _cfg.Operators)
        {
            list.Add(new { id = op, label = "Operations", role = "operator" });
        }

        foreach (var (teamKey, team) in _cfg.Teams)
        {
            foreach (var member in team.Members)
            {
                list.Add(new
                {
                    id = member,
                    label = $"{team.Name} reviewer",
                    role = "reviewer",
                    team = teamKey
                });
            }
        }

        return list.ToArray();
    }

    private static string? ResolveHostName(HttpRequest req)
    {
        var forwarded = req.Headers["X-Forwarded-Host"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            var first = forwarded.Split(',')[0].Trim();
            var colonIdx = first.LastIndexOf(':');
            if (colonIdx > 0 && !first.EndsWith(']'))
            {
                return first[..colonIdx];
            }
            return first;
        }

        return req.Host.Host;
    }

    private static IActionResult JsonError(int statusCode, string message) =>
        new ObjectResult(new { error = message }) { StatusCode = statusCode };
}
