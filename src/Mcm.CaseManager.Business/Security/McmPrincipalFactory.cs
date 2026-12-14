using System.Security.Claims;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Security;

/// <summary>
/// Builds the signed-in principal from the app's own database: the sign-in cookie carries only
/// the user id and session id, and roles and permissions are read fresh on every request
/// (requirements ADM-8). A disabled or unknown user gets an unauthenticated principal.
/// </summary>
public static class McmPrincipalFactory
{
    public const string AuthenticationType = "mcm";

    public static ClaimsPrincipal Create(UserAccessData? user, string? sessionId, Guid? loginId = null)
    {
        if (user is null || !user.IsActive)
            return new ClaimsPrincipal(new ClaimsIdentity());

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(McmClaimTypes.UserId, user.Id.ToString()),
            new(ClaimTypes.Name, user.DisplayName),
        };
        if (!string.IsNullOrEmpty(sessionId))
            claims.Add(new Claim(McmClaimTypes.SessionId, sessionId));
        if (loginId is { } login)
            claims.Add(new Claim(McmClaimTypes.LoginId, login.ToString()));
        foreach (var role in McmRoles.Expand(user.Roles))
            claims.Add(new Claim(ClaimTypes.Role, role));
        foreach (var permission in user.Roles.Where(McmPermissions.All.Contains))
            claims.Add(new Claim(McmClaimTypes.Permission, permission));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationType, ClaimTypes.Name, ClaimTypes.Role));
    }

    public static Guid? GetUserId(ClaimsPrincipal? principal)
        => principal?.Identity?.IsAuthenticated == true
           && Guid.TryParse(principal.FindFirst(McmClaimTypes.UserId)?.Value, out var id)
            ? id
            : null;

    public static string? GetSessionId(ClaimsPrincipal? principal)
        => principal?.FindFirst(McmClaimTypes.SessionId)?.Value;

    /// <summary>The sign-in account the session started with, if any (none for the development sign-in).</summary>
    public static Guid? GetLoginId(ClaimsPrincipal? principal)
        => Guid.TryParse(principal?.FindFirst(McmClaimTypes.LoginId)?.Value, out var id) ? id : null;
}
