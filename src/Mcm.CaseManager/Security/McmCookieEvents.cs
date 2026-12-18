using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Npgsql;

namespace Mcm.CaseManager.Security;

public static class McmCookieEvents
{
    /// <summary>
    /// On every request: look the user up in the database and replace the cookie's principal
    /// with one carrying their current roles and permissions (ADM-8). A disabled or unknown user
    /// is signed out.
    /// </summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var userId = McmPrincipalFactory.GetUserId(context.Principal);
        var sessionId = McmPrincipalFactory.GetSessionId(context.Principal);
        var loginId = McmPrincipalFactory.GetLoginId(context.Principal);
        if (userId is null)
        {
            context.RejectPrincipal();
            return;
        }

        var dataSource = context.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();
        var user = await PostgresDal.ForSystem(dataSource).Users
            .GetAccessAsync(userId.Value, loginId, context.HttpContext.RequestAborted);
        var principal = McmPrincipalFactory.Create(user, sessionId, loginId);
        if (principal.Identity?.IsAuthenticated != true)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        context.ReplacePrincipal(principal);

        // The page's activity ping (js/session.js) renews the cookie every time, not only once
        // half its life has passed, so it runs out a full idle limit after the last activity.
        if (context.HttpContext.Request.Path.Equals(McmSession.AlivePath, StringComparison.OrdinalIgnoreCase))
            context.ShouldRenew = true;
    }
}

/// <summary>Sign-in session lifetime (SEC-5).</summary>
public static class McmSession
{
    /// <summary>A session ends after this long without activity.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Where an open page reports activity (js/session.js); renews the sign-in cookie.</summary>
    public const string AlivePath = "/session/alive";

    /// <summary>Where an open page goes after the idle limit (js/session.js); signs out and logs a timeout.</summary>
    public const string TimedOutPath = "/session/timed-out";
}
