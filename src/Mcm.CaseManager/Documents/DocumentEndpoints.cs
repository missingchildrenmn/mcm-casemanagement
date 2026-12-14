using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Microsoft.Net.Http.Headers;

namespace Mcm.CaseManager.Documents;

/// <summary>
/// Serves stored files (DOC-2, DOC-3, SEC-10). <c>GET /documents/{id}/file</c> shows a file in
/// the browser when its type is safe to show (images, PDF, plain text; 415 otherwise);
/// <c>?download=true</c> sends it as a download, which needs the Download permission. Never
/// cached; the content type comes from the stored file name, never from the browser.
/// </summary>
public static class DocumentEndpoints
{
    /// <summary>For a file shown inline: nothing may run, and only this app's pages may frame it.</summary>
    private const string FileContentSecurityPolicy =
        "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'self'";

    /// <summary>A PDF also needs the browser's PDF viewer, which CSP counts as an object.</summary>
    private const string PdfContentSecurityPolicy =
        "default-src 'none'; object-src 'self'; img-src 'self'; style-src 'unsafe-inline'; frame-ancestors 'self'";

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

        var use = download == true ? FileUse.Download : FileUse.ViewInBrowser;
        var (document, result) = await files.OpenAsync(id, use, http.User, http.RequestAborted);
        if (document is null)
        {
            http.Response.StatusCode = result switch
            {
                FileOpenResult.DownloadNotAllowed => StatusCodes.Status403Forbidden,
                FileOpenResult.NotViewable => StatusCodes.Status415UnsupportedMediaType,
                _ => StatusCodes.Status404NotFound,
            };
            return;
        }

        var inline = use == FileUse.ViewInBrowser;
        var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        // filename and filename* (UTF-8), so names with accents arrive intact.
        disposition.SetHttpFileName(document.FileName);
        var headers = http.Response.Headers;
        http.Response.ContentType = document.ContentType.StartsWith("text/", StringComparison.Ordinal)
            ? document.ContentType + "; charset=utf-8"
            : document.ContentType;
        http.Response.ContentLength = document.SizeBytes;
        headers[HeaderNames.ContentDisposition] = disposition.ToString();
        headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0";
        headers[HeaderNames.ContentSecurityPolicy] = DocumentValues.IsPdf(document.ContentType)
            ? PdfContentSecurityPolicy
            : FileContentSecurityPolicy;
        headers[HeaderNames.XFrameOptions] = "SAMEORIGIN";
        if (!await files.CopyToAsync(id, http.Response.Body, http.RequestAborted))
            http.Abort();
    }
}
