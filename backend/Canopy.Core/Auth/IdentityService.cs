using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Canopy.Core.Config;
using Canopy.Core.Domain;

namespace Canopy.Core.Auth;

public sealed class ActorContext
{
    public required string Actor { get; init; }
    public required bool IsOperator { get; init; }
    public required IReadOnlySet<string> Teams { get; init; }
    public required string CsrfToken { get; init; }
    public string? SetSessionCookieValue { get; init; }
    public string? DisplayName { get; init; }
    public string? UserPrincipalName { get; init; }
}

public sealed record AzurePrincipalDetails(
    string ObjectId,
    string? DisplayName,
    string? UserPrincipalName);

public sealed class DemoSessionPayload
{
    [JsonPropertyName("actor")]
    public string Actor { get; set; } = string.Empty;

    [JsonPropertyName("csrf")]
    public string Csrf { get; set; } = string.Empty;
}

public sealed class IdentityService
{
    public const string SessionCookieName = "canopy_session";
    public const string CsrfHeaderName = "X-CSRF-Token";

    private static readonly HashSet<string> AllowedDemoHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "127.0.0.1",
        "::1",
        "backend",
        "canopy-backend"
    };

    private readonly CanopyConfig _cfg;
    private readonly byte[] _sessionKeyBytes;
    private readonly IGraphGroupResolver? _graphGroupResolver;

    public IdentityService(CanopyConfig cfg, string sessionKeyHex, IGraphGroupResolver? graphGroupResolver = null)
    {
        _cfg = cfg;
        _sessionKeyBytes = Encoding.UTF8.GetBytes(sessionKeyHex);
        _graphGroupResolver = graphGroupResolver;
    }

    public ActorContext Authenticate(
        string? hostName,
        string? remoteIp,
        string? clientPrincipalHeader,
        string? sessionCookieValue,
        string method,
        string? csrfHeaderValue)
    {
        var (actor, displayName, userPrincipalName, csrf, newCookie) = ResolvePrincipalAndSession(
            hostName,
            remoteIp,
            clientPrincipalHeader,
            sessionCookieValue);

        var (isOps, teams) = ResolveExplicitRoles(actor);

        return FinalizeActorContext(
            actor,
            displayName,
            userPrincipalName,
            isOps,
            teams,
            csrf,
            newCookie,
            method,
            csrfHeaderValue);
    }

    public async Task<ActorContext> AuthenticateAsync(
        string? hostName,
        string? remoteIp,
        string? clientPrincipalHeader,
        string? sessionCookieValue,
        string method,
        string? csrfHeaderValue,
        CancellationToken ct = default)
    {
        var (actor, displayName, userPrincipalName, csrf, newCookie) = ResolvePrincipalAndSession(
            hostName,
            remoteIp,
            clientPrincipalHeader,
            sessionCookieValue);

        var (isOps, teams) = await ResolveRolesAsync(actor, ct);

        return FinalizeActorContext(
            actor,
            displayName,
            userPrincipalName,
            isOps,
            teams,
            csrf,
            newCookie,
            method,
            csrfHeaderValue);
    }

    public async Task<(bool IsOperator, IReadOnlySet<string> Teams)> ResolveRolesAsync(
        string actor,
        CancellationToken ct = default)
    {
        var (isOps, teams) = ResolveExplicitRoles(actor);

        if (_graphGroupResolver is null)
        {
            return (isOps, teams);
        }

        var groupIds = CollectConfiguredGroupIds();
        if (groupIds.Count == 0)
        {
            return (isOps, teams);
        }

        var memberGroups = await _graphGroupResolver.CheckMemberGroupsAsync(actor, groupIds, ct);
        if (memberGroups.Count == 0)
        {
            return (isOps, teams);
        }

        var matched = new HashSet<string>(memberGroups, StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(_cfg.OperatorGroupId)
            && matched.Contains(_cfg.OperatorGroupId))
        {
            isOps = true;
        }

        foreach (var (teamKey, teamCfg) in _cfg.Teams)
        {
            if (!string.IsNullOrWhiteSpace(teamCfg.EntraGroupId)
                && matched.Contains(teamCfg.EntraGroupId))
            {
                teams.Add(teamKey);
            }
        }

        return (isOps, teams);
    }

    private (string Actor, string? DisplayName, string? UserPrincipalName, string Csrf, string? NewCookie)
        ResolvePrincipalAndSession(
            string? hostName,
            string? remoteIp,
            string? clientPrincipalHeader,
            string? sessionCookieValue)
    {
        string actor;
        string? displayName = null;
        string? userPrincipalName = null;
        string csrf;
        string? newCookie = null;

        if (_cfg.Mode == "demo")
        {
            ValidateDemoLocality(hostName, remoteIp);

            var payload = TryVerifySessionCookie(sessionCookieValue);
            if (payload is not null && IsConfiguredActor(payload.Actor))
            {
                actor = payload.Actor;
                csrf = payload.Csrf;
            }
            else
            {
                actor = _cfg.Operators.FirstOrDefault()
                    ?? _cfg.AllConfiguredActors().FirstOrDefault()
                    ?? throw new ForbiddenException("No demo actors configured");
                csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
                newCookie = CreateSessionCookie(actor, csrf);
            }
        }
        else
        {
            var principal = ParseAzurePrincipalDetails(clientPrincipalHeader);
            actor = principal.ObjectId;
            displayName = principal.DisplayName;
            userPrincipalName = principal.UserPrincipalName;

            var payload = TryVerifySessionCookie(sessionCookieValue);
            if (payload is not null && string.Equals(payload.Actor, actor, StringComparison.Ordinal))
            {
                csrf = payload.Csrf;
            }
            else
            {
                csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
                newCookie = CreateSessionCookie(actor, csrf);
            }
        }

        return (actor, displayName, userPrincipalName, csrf, newCookie);
    }

    private (bool IsOperator, HashSet<string> Teams) ResolveExplicitRoles(string actor)
    {
        var isOps = _cfg.Operators.Contains(actor, StringComparer.Ordinal);
        var teams = _cfg.Teams
            .Where(kvp => kvp.Value.Members.Contains(actor, StringComparer.Ordinal))
            .Select(kvp => kvp.Key)
            .ToHashSet(StringComparer.Ordinal);
        return (isOps, teams);
    }

    private List<string> CollectConfiguredGroupIds()
    {
        var groupIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(_cfg.OperatorGroupId))
        {
            groupIds.Add(_cfg.OperatorGroupId);
        }

        foreach (var team in _cfg.Teams.Values)
        {
            if (!string.IsNullOrWhiteSpace(team.EntraGroupId))
            {
                groupIds.Add(team.EntraGroupId);
            }
        }

        return groupIds;
    }

    private static ActorContext FinalizeActorContext(
        string actor,
        string? displayName,
        string? userPrincipalName,
        bool isOps,
        IReadOnlySet<string> teams,
        string csrf,
        string? newCookie,
        string method,
        string? csrfHeaderValue)
    {
        if (!isOps && teams.Count == 0)
        {
            throw new ForbiddenException("User is not configured as an operator or team reviewer");
        }

        if (HttpMethodsRequiresCsrf(method))
        {
            if (string.IsNullOrEmpty(csrfHeaderValue) || !ConstantTimeEquals(csrf, csrfHeaderValue))
            {
                throw new ForbiddenException("Missing or invalid CSRF token");
            }
        }

        return new ActorContext
        {
            Actor = actor,
            IsOperator = isOps,
            Teams = teams,
            CsrfToken = csrf,
            SetSessionCookieValue = newCookie,
            DisplayName = displayName,
            UserPrincipalName = userPrincipalName
        };
    }

    public (string CookieValue, string CsrfToken) SwitchDemoActor(string requestedActor)
    {
        if (_cfg.Mode != "demo")
        {
            throw new NotFoundException("Actor switching is only available in demo mode");
        }

        if (!IsConfiguredActor(requestedActor))
        {
            throw new ValidationException("Unknown demo actor");
        }

        var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        return (CreateSessionCookie(requestedActor, csrf), csrf);
    }

    public string CreateSessionCookie(string actor, string csrf)
    {
        var json = JsonSerializer.Serialize(new DemoSessionPayload { Actor = actor, Csrf = csrf });
        var dataB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(json));
        var sig = ComputeHmac(dataB64);
        return $"{dataB64}.{sig}";
    }

    public DemoSessionPayload? TryVerifySessionCookie(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue))
        {
            return null;
        }

        var dot = cookieValue.IndexOf('.');
        if (dot <= 0 || dot >= cookieValue.Length - 1)
        {
            return null;
        }

        var dataB64 = cookieValue[..dot];
        var sig = cookieValue[(dot + 1)..];
        var expected = ComputeHmac(dataB64);
        if (!ConstantTimeEquals(expected, sig))
        {
            return null;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Base64UrlDecode(dataB64));
            var payload = JsonSerializer.Deserialize<DemoSessionPayload>(json);
            if (payload is null || string.IsNullOrEmpty(payload.Actor) || string.IsNullOrEmpty(payload.Csrf))
            {
                return null;
            }
            return payload;
        }
        catch
        {
            return null;
        }
    }

    public string ParseAzurePrincipal(string? headerValue) =>
        ParseAzurePrincipalDetails(headerValue).ObjectId;

    public AzurePrincipalDetails ParseAzurePrincipalDetails(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            throw new UnauthorizedException("Authentication required");
        }

        try
        {
            var raw = Convert.FromBase64String(headerValue);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (!root.TryGetProperty("auth_typ", out var authTyp)
                || !root.TryGetProperty("claims", out var claimsElem)
                || claimsElem.ValueKind != JsonValueKind.Array)
            {
                throw new UnauthorizedException("Invalid client principal");
            }

            var claims = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var claim in claimsElem.EnumerateArray())
            {
                var typ = claim.GetProperty("typ").GetString();
                var val = claim.GetProperty("val").GetString();
                if (!string.IsNullOrEmpty(typ) && val is not null)
                {
                    claims[typ] = val;
                }
            }

            claims.TryGetValue("tid", out var tenant);
            if (string.IsNullOrEmpty(tenant))
            {
                claims.TryGetValue("http://schemas.microsoft.com/identity/claims/tenantid", out tenant);
            }

            claims.TryGetValue("oid", out var actor);
            if (string.IsNullOrEmpty(actor))
            {
                claims.TryGetValue("http://schemas.microsoft.com/identity/claims/objectidentifier", out actor);
            }

            if (!string.Equals(authTyp.GetString(), "aad", StringComparison.Ordinal)
                || !string.Equals(tenant, _cfg.TenantId, StringComparison.Ordinal)
                || string.IsNullOrEmpty(actor))
            {
                throw new ForbiddenException("Principal does not match configured tenant");
            }

            claims.TryGetValue("name", out var displayName);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = null;
            }

            string? upn = null;
            if (claims.TryGetValue("preferred_username", out var preferred) && !string.IsNullOrWhiteSpace(preferred))
            {
                upn = preferred;
            }
            else if (claims.TryGetValue("upn", out var shortUpn) && !string.IsNullOrWhiteSpace(shortUpn))
            {
                upn = shortUpn;
            }
            else if (claims.TryGetValue("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn", out var xmlUpn)
                && !string.IsNullOrWhiteSpace(xmlUpn))
            {
                upn = xmlUpn;
            }

            return new AzurePrincipalDetails(actor, displayName, upn);
        }
        catch (UnauthorizedException)
        {
            throw;
        }
        catch (ForbiddenException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new UnauthorizedException("Invalid client principal header");
        }
    }

    private void ValidateDemoLocality(string? hostName, string? remoteIp)
    {
        var cleanHost = (hostName ?? string.Empty).Trim().Trim('[', ']');
        if (!AllowedDemoHosts.Contains(cleanHost))
        {
            throw new ForbiddenException("Demo mode is restricted to localhost");
        }

        if (string.IsNullOrWhiteSpace(remoteIp))
        {
            return;
        }

        if (IPAddress.TryParse(remoteIp, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (IPAddress.IsLoopback(ip))
            {
                return;
            }

            if (_cfg.AllowContainerDemo && IsPrivateContainerNetwork(ip))
            {
                return;
            }
        }

        throw new ForbiddenException("Demo mode only accepts local connections");
    }

    private static bool IsPrivateContainerNetwork(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        // RFC 1918 private networks used by Docker bridge networks (172.16.0.0/12, 10.0.0.0/8, 192.168.0.0/16)
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private bool IsConfiguredActor(string actor) =>
        _cfg.AllConfiguredActors().Contains(actor, StringComparer.Ordinal);

    private static bool HttpMethodsRequiresCsrf(string method) =>
        method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        || method.Equals("PUT", StringComparison.OrdinalIgnoreCase)
        || method.Equals("PATCH", StringComparison.OrdinalIgnoreCase)
        || method.Equals("DELETE", StringComparison.OrdinalIgnoreCase);

    private string ComputeHmac(string data)
    {
        using var hmac = new HMACSHA256(_sessionKeyBytes);
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        return Base64UrlEncode(hash);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
