using System.Net.Mime;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Microsoft.Net.Http.Headers;

namespace Mcm.CaseManager.Documents;

/// <summary>
/// Serves stored files (DOC-2, DOC-3, SEC-10). <c>GET /documents/{id}/file</c> shows a file in
/// the browser when its type is safe to show (images, PDF, plain text); anything else, and
/// <c>?download=true</c>, is sent as a download, which needs the Download permission. Never
/// cached; the content type comes from the stored file name, never from the browser. Other types
/// asked for without <c>?download=true</c> get 415.
/// </summary>
public static class DocumentEndpoints
{
    /// <summary>For a file shown inline: nothing may run, and only this app's pages may frame it.</summary>
    private const string FileContentSecurityPolicy =
        "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'self'";

    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/documents/{id:guid}/file", ServeAsync).RequireAuthorization();
        return app;
    }

    private static async Task ServeAsync(Guid id, bool? download, HttpContext http, DocumentFiles files, IUserContext userContext)
    {
        // The data layer must act as the user who made this request.
        if (userContext.UserId is not { } userId || userId != McmPrincipalFactory.GetUserId(http.User))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var document = await files.OpenAsync(id, download == true, http.User, http.RequestAborted);
        if (document is null)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var inline = download != true && DocumentValues.IsShownInline(document.ContentType);
        if (!inline && download != true)
        {
            // Not a type the browser can show safely: it can only be downloaded (?download=true).
            http.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        var headers = http.Response.Headers;
        http.Response.ContentType = document.ContentType;
        http.Response.ContentLength = document.SizeBytes;
        headers[HeaderNames.ContentDisposition] = new ContentDisposition
        {
            Inline = inline,
            FileName = document.FileName,
        }.ToString();
        headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0";
        headers[HeaderNames.ContentSecurityPolicy] = FileContentSecurityPolicy;
        headers[HeaderNames.XFrameOptions] = "SAMEORIGIN";
        if (!await files.CopyToAsync(id, http.Response.Body, http.RequestAborted))
            http.Abort();
    }
}
