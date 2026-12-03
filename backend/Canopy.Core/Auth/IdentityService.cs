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

public sealed record AzurePrincipalDetails(string ObjectId, string? DisplayName, string? UserPrincipalName);

public sealed class DemoSessionPayload
{
    [JsonPropertyName("actor")] public string Actor { get; set; } = string.Empty;
    [JsonPropertyName("csrf")] public string Csrf { get; set; } = string.Empty;
}

public sealed class IdentityService
{
    public const string SessionCookieName = "canopy_session";
    public const string CsrfHeaderName = "X-CSRF-Token";

    private static readonly HashSet<string> AllowedDemoHosts = new(StringComparer.OrdinalIgnoreCase)
        { "localhost", "127.0.0.1", "::1", "backend", "canopy-backend" };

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
        string? hostName, string? remoteIp, string? clientPrincipalHeader,
        string? sessionCookieValue, string method, string? csrfHeaderValue)
    {
        var (actor, display, upn, csrf, newCookie) = ResolvePrincipalAndSession(hostName, remoteIp, clientPrincipalHeader, sessionCookieValue);
        var (isOps, teams) = ResolveExplicitRoles(actor);
        return FinalizeActorContext(actor, display, upn, isOps, teams, csrf, newCookie, method, csrfHeaderValue);
    }

    public async Task<ActorContext> AuthenticateAsync(
        string? hostName, string? remoteIp, string? clientPrincipalHeader,
        string? sessionCookieValue, string method, string? csrfHeaderValue, CancellationToken ct = default)
    {
        var (actor, display, upn, csrf, newCookie) = ResolvePrincipalAndSession(hostName, remoteIp, clientPrincipalHeader, sessionCookieValue);
        var (isOps, teams) = await ResolveRolesAsync(actor, ct);
        return FinalizeActorContext(actor, display, upn, isOps, teams, csrf, newCookie, method, csrfHeaderValue);
    }

    public async Task<(bool IsOperator, IReadOnlySet<string> Teams)> ResolveRolesAsync(string actor, CancellationToken ct = default)
    {
        var (isOps, teams) = ResolveExplicitRoles(actor);
        if (_graphGroupResolver is null) return (isOps, teams);

        var groupIds = new List<string>();
        if (!string.IsNullOrWhiteSpace(_cfg.OperatorGroupId)) groupIds.Add(_cfg.OperatorGroupId);
        foreach (var t in _cfg.Teams.Values)
            if (!string.IsNullOrWhiteSpace(t.EntraGroupId)) groupIds.Add(t.EntraGroupId);
        if (groupIds.Count == 0) return (isOps, teams);

        var memberGroups = await _graphGroupResolver.CheckMemberGroupsAsync(actor, groupIds, ct);
        if (memberGroups.Count == 0) return (isOps, teams);

        var matched = new HashSet<string>(memberGroups, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(_cfg.OperatorGroupId) && matched.Contains(_cfg.OperatorGroupId)) isOps = true;
        foreach (var (teamKey, teamCfg) in _cfg.Teams)
            if (!string.IsNullOrWhiteSpace(teamCfg.EntraGroupId) && matched.Contains(teamCfg.EntraGroupId))
                teams.Add(teamKey);

        return (isOps, teams);
    }

    private (string Actor, string? DisplayName, string? Upn, string Csrf, string? NewCookie)
        ResolvePrincipalAndSession(string? hostName, string? remoteIp, string? clientPrincipalHeader, string? sessionCookieValue)
    {
        if (_cfg.Mode == "demo")
        {
            ValidateDemoLocality(hostName, remoteIp);
            var payload = TryVerifySessionCookie(sessionCookieValue);
            if (payload is not null && IsConfiguredActor(payload.Actor))
                return (payload.Actor, null, null, payload.Csrf, null);

            var actor = _cfg.Operators.FirstOrDefault()
                ?? _cfg.AllConfiguredActors().FirstOrDefault()
                ?? throw new ForbiddenException("No demo actors configured");
            var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            return (actor, null, null, csrf, CreateSessionCookie(actor, csrf));
        }
        else
        {
            var principal = ParseAzurePrincipalDetails(clientPrincipalHeader);
            var payload = TryVerifySessionCookie(sessionCookieValue);
            if (payload is not null && string.Equals(payload.Actor, principal.ObjectId, StringComparison.Ordinal))
                return (principal.ObjectId, principal.DisplayName, principal.UserPrincipalName, payload.Csrf, null);

            var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            return (principal.ObjectId, principal.DisplayName, principal.UserPrincipalName, csrf, CreateSessionCookie(principal.ObjectId, csrf));
        }
    }

    private (bool IsOperator, HashSet<string> Teams) ResolveExplicitRoles(string actor) =>
        (_cfg.Operators.Contains(actor, StringComparer.Ordinal),
         _cfg.Teams.Where(k => k.Value.Members.Contains(actor, StringComparer.Ordinal)).Select(k => k.Key).ToHashSet(StringComparer.Ordinal));

    private static ActorContext FinalizeActorContext(
        string actor, string? displayName, string? upn, bool isOps, IReadOnlySet<string> teams,
        string csrf, string? newCookie, string method, string? csrfHeaderValue)
    {
        if (!isOps && teams.Count == 0)
            throw new ForbiddenException("User is not configured as an operator or team reviewer");

        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            || method.Equals("PUT", StringComparison.OrdinalIgnoreCase)
            || method.Equals("PATCH", StringComparison.OrdinalIgnoreCase)
            || method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(csrfHeaderValue) || !ConstantTimeEquals(csrf, csrfHeaderValue))
                throw new ForbiddenException("Missing or invalid CSRF token");
        }

        return new ActorContext
        {
            Actor = actor, IsOperator = isOps, Teams = teams, CsrfToken = csrf,
            SetSessionCookieValue = newCookie, DisplayName = displayName, UserPrincipalName = upn
        };
    }

    public (string CookieValue, string CsrfToken) SwitchDemoActor(string requestedActor)
    {
        if (_cfg.Mode != "demo") throw new NotFoundException("Actor switching is only available in demo mode");
        if (!IsConfiguredActor(requestedActor)) throw new ValidationException("Unknown demo actor");
        var csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        return (CreateSessionCookie(requestedActor, csrf), csrf);
    }

    public string CreateSessionCookie(string actor, string csrf)
    {
        var b64 = Base64UrlEncode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new DemoSessionPayload { Actor = actor, Csrf = csrf })));
        return $"{b64}.{ComputeHmac(b64)}";
    }

    public DemoSessionPayload? TryVerifySessionCookie(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue)) return null;
        var dot = cookieValue.IndexOf('.');
        if (dot <= 0 || dot >= cookieValue.Length - 1) return null;

        var dataB64 = cookieValue[..dot];
        if (!ConstantTimeEquals(ComputeHmac(dataB64), cookieValue[(dot + 1)..])) return null;

        try
        {
            var payload = JsonSerializer.Deserialize<DemoSessionPayload>(Encoding.UTF8.GetString(Base64UrlDecode(dataB64)));
            return payload is null || string.IsNullOrEmpty(payload.Actor) || string.IsNullOrEmpty(payload.Csrf) ? null : payload;
        }
        catch { return null; }
    }

    public string ParseAzurePrincipal(string? headerValue) => ParseAzurePrincipalDetails(headerValue).ObjectId;

    public AzurePrincipalDetails ParseAzurePrincipalDetails(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) throw new UnauthorizedException("Authentication required");
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(headerValue));
            var root = doc.RootElement;
            if (!root.TryGetProperty("auth_typ", out var authTyp)
                || !root.TryGetProperty("claims", out var claimsElem) || claimsElem.ValueKind != JsonValueKind.Array)
                throw new UnauthorizedException("Invalid client principal");

            var claims = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var c in claimsElem.EnumerateArray())
            {
                var typ = c.GetProperty("typ").GetString();
                var val = c.GetProperty("val").GetString();
                if (!string.IsNullOrEmpty(typ) && val is not null) claims[typ] = val;
            }

            string? FirstClaim(params string[] keys) =>
                keys.Select(k => claims.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null).FirstOrDefault(v => v is not null);

            var tenant = FirstClaim("tid", "http://schemas.microsoft.com/identity/claims/tenantid");
            var actor = FirstClaim("oid", "http://schemas.microsoft.com/identity/claims/objectidentifier");
            if (!string.Equals(authTyp.GetString(), "aad", StringComparison.Ordinal)
                || !string.Equals(tenant, _cfg.TenantId, StringComparison.Ordinal) || string.IsNullOrEmpty(actor))
                throw new ForbiddenException("Principal does not match configured tenant");

            var displayName = FirstClaim("name");
            var upn = FirstClaim("preferred_username", "upn", "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn");
            return new AzurePrincipalDetails(actor, displayName, upn);
        }
        catch (UnauthorizedException) { throw; }
        catch (ForbiddenException) { throw; }
        catch { throw new UnauthorizedException("Invalid client principal header"); }
    }

    private void ValidateDemoLocality(string? hostName, string? remoteIp)
    {
        var cleanHost = (hostName ?? string.Empty).Trim().Trim('[', ']');
        if (!AllowedDemoHosts.Contains(cleanHost))
            throw new ForbiddenException("Demo mode is restricted to localhost");

        if (string.IsNullOrWhiteSpace(remoteIp)) return;
        if (IPAddress.TryParse(remoteIp, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || (_cfg.AllowContainerDemo && IsPrivateContainerNetwork(ip))) return;
        }
        throw new ForbiddenException("Demo mode only accepts local connections");
    }

    private static bool IsPrivateContainerNetwork(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));
    }

    private bool IsConfiguredActor(string actor) => _cfg.AllConfiguredActors().Contains(actor, StringComparer.Ordinal);
    private string ComputeHmac(string data) => Base64UrlEncode(HMACSHA256.HashData(_sessionKeyBytes, Encoding.UTF8.GetBytes(data)));
    private static bool ConstantTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Base64UrlDecode(string input)
    {
        var p = input.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String((p.Length % 4) switch { 2 => p + "==", 3 => p + "=", _ => p });
    }
}
