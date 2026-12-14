using System.Security.Claims;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Mcm.CaseManager.Security;

public static class SignInEndpoints
{
    public static void MapSignInEndpoints(this WebApplication app)
    {
        // Development-only sign-in as a synthetic user, until the real providers exist (stage 7).
        // Refused unless enabled in configuration and the database is marked development or test.
        app.MapPost("/dev/sign-in", async (
                HttpContext http,
                [FromForm] Guid userId,
                McmEnvironment environment,
                NpgsqlDataSource dataSource) =>
            {
                if (!environment.DevSignInEnabled)
                    return Results.NotFound();

                var user = await PostgresDal.ForSystem(dataSource).Users.GetAccessAsync(userId, http.RequestAborted);
                if (user is not { IsActive: true })
                    return Results.LocalRedirect("/sign-in?failed=1");

                var sessionId = Guid.CreateVersion7().ToString("N");
                var identity = new ClaimsIdentity(
                    [
                        new Claim(McmClaimTypes.UserId, user.Id.ToString()),
                        new Claim(McmClaimTypes.SessionId, sessionId),
                        new Claim(ClaimTypes.Name, user.DisplayName),
                    ],
                    CookieAuthenticationDefaults.AuthenticationScheme);
                await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

                var dal = PostgresDal.ForUser(dataSource, user.Id, sessionId);
                await dal.Users.RecordSignInAsync(user.Id, http.RequestAborted);
                await dal.Audit.WriteAccessAsync(new AccessLogEntry(
                    AccessAction.SignIn, Detail: "development sign-in; " + DeviceDescription.From(http.Request.Headers.UserAgent)),
                    http.RequestAborted);

                return Results.LocalRedirect("/");
            })
            .AllowAnonymous();

        // Binds no form fields, so minimal-API antiforgery wouldn't check it on its own: checked
        // here, so another site can't sign people out.
        app.MapPost("/sign-out", async (HttpContext http, IAntiforgery antiforgery, NpgsqlDataSource dataSource) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();

                var userId = McmPrincipalFactory.GetUserId(http.User);
                if (userId is not null)
                {
                    await PostgresDal.ForUser(dataSource, userId.Value, McmPrincipalFactory.GetSessionId(http.User))
                        .Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignOut), http.RequestAborted);
                }
                await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return Results.LocalRedirect("/sign-in?signedOut=1");
            })
            .AllowAnonymous();
    }
}

/// <summary>
/// A coarse device description for the sign-in history (AUD-10): kind of device and browser,
/// never the full user-agent string.
/// </summary>
public static class DeviceDescription
{
    public static string From(string? userAgent)
    {
        var ua = userAgent ?? string.Empty;
        var device = ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)
                     || (ua.Contains("Android", StringComparison.OrdinalIgnoreCase) && !ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase))
            ? "tablet"
            : ua.Contains("Mobile", StringComparison.OrdinalIgnoreCase) || ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                ? "phone"
                : "computer";
        var browser = ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge"
            : ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox"
            : ua.Contains("Chrome/", StringComparison.Ordinal) || ua.Contains("CriOS/", StringComparison.Ordinal) ? "Chrome"
            : ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari"
            : "other browser";
        return $"{device}, {browser}";
    }
}
