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

        // Activity ping from an open page (js/session.js, SEC-5). Signed-in users only (the
        // fallback policy); the cookie handler renews the cookie (McmCookieEvents). It changes
        // nothing else, so another site posting here could at most keep a session alive.
        // The page sends the user it was shown for: if the browser has since signed in as
        // someone else (another tab), the answer is 409 and the page reloads as that person.
        app.MapPost(McmSession.AlivePath, (HttpContext http, [FromQuery] Guid? user) =>
            {
                if (user is null || user == McmPrincipalFactory.GetUserId(http.User))
                    return Results.NoContent();
                // Else the status-code page would re-run this POST as /not-found and answer 400.
                if (http.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } pages)
                    pages.Enabled = false;
                return Results.Conflict();
            })
            .DisableAntiforgery();

        // Binds no form fields, so minimal-API antiforgery wouldn't check it on its own: checked
        // here, so another site can't sign people out.
        app.MapPost("/sign-out", async (HttpContext http, IAntiforgery antiforgery, NpgsqlDataSource dataSource) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();

                await EndSessionAsync(http, dataSource, AccessAction.SignOut);
                return Results.LocalRedirect("/sign-in?signedOut=1");
            })
            .AllowAnonymous();

        // An open page saw no activity for the idle limit (js/session.js, SEC-5): sign out on the
        // server too, so the cookie can't be renewed afterwards, and log the timeout (AUD-10).
        app.MapPost(McmSession.TimedOutPath, async (HttpContext http, IAntiforgery antiforgery, NpgsqlDataSource dataSource) =>
            {
                if (http.User.Identity?.IsAuthenticated == true)
                {
                    // Only the user the page was shown for: if another tab has since signed in
                    // as someone else, that session isn't this page's to end.
                    var form = await http.Request.ReadFormAsync(http.RequestAborted);
                    if (!Guid.TryParse(form["userId"], out var pageUser) || pageUser != McmPrincipalFactory.GetUserId(http.User))
                        return Results.LocalRedirect("/sign-in?timedOut=1");
                    // The token is tied to the user, so it's checked only while still signed in.
                    if (!await antiforgery.IsRequestValidAsync(http))
                        return Results.BadRequest();
                    await EndSessionAsync(http, dataSource, AccessAction.SessionTimeout);
                }
                return Results.LocalRedirect("/sign-in?timedOut=1");
            })
            .AllowAnonymous();
    }

    private static async Task EndSessionAsync(HttpContext http, NpgsqlDataSource dataSource, string action)
    {
        var userId = McmPrincipalFactory.GetUserId(http.User);
        if (userId is not null)
        {
            await PostgresDal.ForUser(dataSource, userId.Value, McmPrincipalFactory.GetSessionId(http.User))
                .Audit.WriteAccessAsync(new AccessLogEntry(action), http.RequestAborted);
        }
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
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
