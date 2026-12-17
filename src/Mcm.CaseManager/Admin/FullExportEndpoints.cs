using System.Globalization;
using System.IO.Compression;
using System.Text;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Mcm.CaseManager.Admin;

/// <summary>
/// ADM-3: <c>GET /admin/export/full</c> streams a zip of every table (CSV) and every file, so MCM
/// is never locked in. Who may is decided in SQL (<see cref="IFullExportDal"/>); every attempt is
/// in the access log, a refused one too. Nothing is written to the server's disk.
/// </summary>
public static class FullExportEndpoints
{
    public const string Path = "/admin/export/full";

    /// <summary>The access-log detail of an export that held records hidden from its maker elsewhere.</summary>
    public const string ExportDetailWithOwnRecords = "full export (includes records hidden from the user: their own)";

    public static IEndpointRouteBuilder MapFullExportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, ExportAsync).RequireAuthorization();
        return app;
    }

    private static async Task ExportAsync(HttpContext http, IFullExportDal dal, IAuditDal audit, IUserContext userContext,
        ILoggerFactory loggers)
    {
        // Timed as "mcm.export.duration" by outcome; the span carries the outcome only (SEC-8).
        using var activity = McmTelemetry.Source.StartActivity("full export");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = McmTelemetry.Outcomes.Failed;
        try
        {
            outcome = await ExportCoreAsync(http, dal, audit, userContext, loggers);
        }
        finally
        {
            activity?.SetTag(McmTelemetry.Tags.Outcome, outcome);
            if (outcome is McmTelemetry.Outcomes.Failed or McmTelemetry.Outcomes.CutOff)
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, outcome);
            McmTelemetry.ExportDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>(McmTelemetry.Tags.Outcome, outcome));
        }
    }

    /// <summary>The export itself; returns its outcome.</summary>
    private static async Task<string> ExportCoreAsync(HttpContext http, IFullExportDal dal, IAuditDal audit, IUserContext userContext,
        ILoggerFactory loggers)
    {
        // The data layer must act as the user who made this request.
        if (userContext.UserId is not { } userId || userId != McmPrincipalFactory.GetUserId(http.User))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return McmTelemetry.Outcomes.Refused;
        }
        if (await dal.RefusalAsync(http.RequestAborted) is { } refusal)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "full_export", Detail: "full export"));
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(refusal, http.RequestAborted);
            return McmTelemetry.Outcomes.Refused;
        }

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName($"mcm-full-export-{stamp}.zip");
        http.Response.ContentType = "application/zip";
        http.Response.Headers[HeaderNames.ContentDisposition] = disposition.ToString();
        http.Response.Headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0";
        // The zip writer finishes its entries with synchronous writes; streamed, never buffered.
        http.Features.Get<IHttpBodyControlFeature>()?.AllowSynchronousIO = true;
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var zip = new ZipArchive(http.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
        try
        {
            // Logged before anything leaves (a download cut short has still taken data with it),
            // from the exported snapshot: when it holds records hidden from the user elsewhere
            // (TEAM-11), the entry says so.
            var manifest = await dal.ExportAsync(path => zip.CreateEntry(path, CompressionLevel.Fastest).Open(),
                hidden => audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Export, RecordType: "full_export",
                    Detail: hidden ? ExportDetailWithOwnRecords : "full export")),
                http.RequestAborted);
            await using (var readme = new StreamWriter(zip.CreateEntry("README.txt", CompressionLevel.Fastest).Open(), new UTF8Encoding(false)))
                await readme.WriteAsync(Readme(manifest, http.User.Identity?.Name));
            // Writes the zip's directory: a failure here is a cut-off download like any other.
            zip.Dispose();
        }
        catch (ChangeRefusedException refused) when (!http.Response.HasStarted)
        {
            // Refused by the snapshot's own check (something changed since the first one): nothing was sent.
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "full_export", Detail: "full export"));
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(refused.Message, http.RequestAborted);
            return McmTelemetry.Outcomes.Refused;
        }
        catch (Exception ex) when (!http.Response.HasStarted)
        {
            // Failed before anything was sent (for example, the access log couldn't be written):
            // an ordinary error, not a cut-off download.
            loggers.CreateLogger(typeof(FullExportEndpoints)).LogWarning("The full export failed before sending ({Error}).", ex.GetType().Name);
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync("The export couldn't start. Try again; if it keeps failing, tell the administrator.", http.RequestAborted);
            return McmTelemetry.Outcomes.Failed;
        }
        catch (Exception ex)
        {
            // Never finish the zip: a cut-off download must not look like a complete export.
            loggers.CreateLogger(typeof(FullExportEndpoints)).LogWarning("The full export failed ({Error}); the download was cut off.", ex.GetType().Name);
            http.Abort();
            return McmTelemetry.Outcomes.CutOff;
        }
        return McmTelemetry.Outcomes.Completed;
    }

    private static string Readme(FullExportManifest manifest, string? by)
    {
        var text = new StringBuilder();
        text.AppendLine("MCM Case Manager: full export (ADM-3)");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Snapshot taken {manifest.SnapshotAt:yyyy-MM-dd HH:mm:ss} UTC by {by ?? "(unknown)"}.");
        text.AppendLine("CONFIDENTIAL: this holds every record MCM keeps, client data included. Keep it encrypted, and delete it when it is no longer needed.");
        if (manifest.IncludesHidden)
            text.AppendLine("It includes records about the person who made it that the app keeps from them (their own person record, cases they take part in, or their own team records).");
        text.AppendLine();
        text.AppendLine("data/ holds one CSV file per table (UTF-8, a header row, PostgreSQL's CSV format: empty means null,");
        text.AppendLine("times are UTC, lists are {a,b}). data/_columns.csv says what each column is. Rows refer to each");
        text.AppendLine("other by id (uuid). The text is exactly as recorded, including what callers and the public wrote:");
        text.AppendLine("load it into a database or an import tool. If you open a file in a spreadsheet, don't let it run");
        text.AppendLine("formulas or links (a cell starting with =, +, - or @ may be one).");
        text.AppendLine();
        text.AppendLine("files/<document id>/<file name> holds every uploaded file exactly as it was uploaded;");
        text.AppendLine("data/mcm.document.csv has each file's details and data/mcm.document_link.csv what it belongs to.");
        text.AppendLine(CultureInfo.InvariantCulture, $"{manifest.Files} files.");
        if (manifest.MissingFiles.Count > 0)
            text.AppendLine("Documents with no stored file (no entry under files/): " + string.Join(", ", manifest.MissingFiles));
        text.AppendLine();
        text.AppendLine("Left out on purpose: " + string.Join(", ", FullExportValues.Excluded)
            + " (sign-in secrets and keys, access codes, and the table that stores file bytes, which are under files/).");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Tables ({manifest.Tables.Count}):");
        foreach (var table in manifest.Tables)
            text.AppendLine("  " + table);
        return text.ToString();
    }
}
