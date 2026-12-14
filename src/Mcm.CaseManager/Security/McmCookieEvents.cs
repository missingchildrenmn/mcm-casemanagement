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
    }
}
