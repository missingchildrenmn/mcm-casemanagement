using Microsoft.Net.Http.Headers;

namespace Mcm.CaseManager.Security;

/// <summary>
/// Security headers on every response, and no-store caching on everything except static assets
/// (which set their own caching), so pages and files aren't kept on volunteers' personal devices
/// (SEC-7). The content security policy allows only what the app itself serves (SEC-6).
/// </summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "font-src 'self'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers[HeaderNames.XContentTypeOptions] = "nosniff";
            // A file endpoint may allow framing by this app's own pages (to show a PDF).
            if (!headers.ContainsKey(HeaderNames.XFrameOptions))
                headers[HeaderNames.XFrameOptions] = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=(self)";
            if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
                headers[HeaderNames.ContentSecurityPolicy] = ContentSecurityPolicy;
            if (!headers.ContainsKey(HeaderNames.CacheControl))
            {
                headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0";
                headers[HeaderNames.Pragma] = "no-cache";
            }
            return Task.CompletedTask;
        });
        return next(context);
    }
}
