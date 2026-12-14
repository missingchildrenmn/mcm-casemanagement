using System.Security.Claims;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Npgsql;

namespace Mcm.CaseManager.Security;

/// <summary>
/// An open Blazor session keeps the principal it started with, so once a minute this checks the
/// user against the database. If the user was disabled, or their roles or permissions changed,
/// the session's sign-in is invalidated and the next page load reads the new roles (ADM-8).
/// The data layer never relies on these claims for case access: it checks the database itself.
/// </summary>
public sealed class McmRevalidatingAuthenticationStateProvider(
    ILoggerFactory loggerFactory,
    NpgsqlDataSource dataSource) : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticationState);
        var current = authenticationState.User;
        var userId = McmPrincipalFactory.GetUserId(current);
        if (userId is null)
            return false;

        var loginId = McmPrincipalFactory.GetLoginId(current);
        var user = await PostgresDal.ForSystem(dataSource).Users.GetAccessAsync(userId.Value, loginId, cancellationToken);
        var fresh = McmPrincipalFactory.Create(user, McmPrincipalFactory.GetSessionId(current), loginId);
        return fresh.Identity?.IsAuthenticated == true
            && SameClaims(current, fresh, ClaimTypes.Role)
            && SameClaims(current, fresh, McmClaimTypes.Permission);
    }

    private static bool SameClaims(ClaimsPrincipal a, ClaimsPrincipal b, string type)
        => a.FindAll(type).Select(c => c.Value).ToHashSet(StringComparer.Ordinal)
            .SetEquals(b.FindAll(type).Select(c => c.Value));
}
