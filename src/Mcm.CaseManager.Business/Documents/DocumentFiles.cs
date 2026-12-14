using System.Security.Claims;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using MimeKit;
using MimeKit.Text;

namespace Mcm.CaseManager.Business.Documents;

/// <summary>
/// Opening a stored file (DOC-2, DOC-3, SEC-10): viewing in the browser for anyone who may see
/// the document, saving to a device only with the Download permission. Every opening, and
/// every refused download, is written to the access log.
/// </summary>
public sealed class DocumentFiles(IDocumentDal dal, IAuditDal audit)
{
    /// <summary>Email files bigger than this are not previewed (they can still be downloaded).</summary>
    public const long MaxEmailPreviewBytes = 25L * 1024 * 1024;

    public static bool CanDownload(ClaimsPrincipal user) => McmPermissions.Has(user, McmPermissions.Download);

    /// <summary>
    /// Checks that <paramref name="user"/> may open the file this way and logs it. Returns the
    /// document, or null (after logging the refusal) if it isn't visible or the download isn't allowed.
    /// </summary>
    public async Task<DocumentData?> OpenAsync(Guid documentId, bool download, ClaimsPrincipal user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        var document = await dal.GetAsync(documentId, ct);
        if (document is null || (download && !CanDownload(user)))
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "document", RecordIds: [documentId],
                Detail: document is null ? "file: not found or not visible" : "download without the Download permission"), ct);
            return null;
        }
        await audit.WriteAccessAsync(new AccessLogEntry(
            download ? AccessAction.Download : AccessAction.ViewFile, RecordType: "document", RecordIds: [documentId],
            CaseId: document.Links.Select(l => l.Record.CaseId).FirstOrDefault(c => c is not null)), ct);
        return document;
    }

    /// <summary>Copies a document's bytes; call <see cref="OpenAsync"/> first.</summary>
    public Task<bool> CopyToAsync(Guid documentId, Stream destination, CancellationToken ct = default)
        => dal.CopyContentToAsync(documentId, destination, ct);

    /// <summary>
    /// The headers, text and attachment list of an .eml or .msg file (DOC-2), for showing on the
    /// document's page. Logged as a file view. Null if the file isn't visible, isn't an email, is
    /// too large to preview or can't be read.
    /// </summary>
    public async Task<EmailPreview?> ReadEmailAsync(Guid documentId, ClaimsPrincipal user, CancellationToken ct = default)
    {
        var document = await OpenAsync(documentId, download: false, user, ct);
        if (document is null || !DocumentValues.IsEmail(document.ContentType) || document.SizeBytes > MaxEmailPreviewBytes)
            return null;
        using var buffer = new MemoryStream();
        if (!await CopyToAsync(documentId, buffer, ct))
            return null;
        buffer.Position = 0;
        try
        {
            return document.ContentType == "application/vnd.ms-outlook"
                ? ReadMsg(buffer)
                : await ReadEmlAsync(buffer, ct);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException
                                       or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            // A damaged or unusual file: no preview, but it can still be downloaded.
            return null;
        }
    }

    private static async Task<EmailPreview> ReadEmlAsync(Stream stream, CancellationToken ct)
    {
        var message = await MimeMessage.LoadAsync(stream, ct);
        var attachments = message.Attachments
            .Select(a => new EmailAttachment(
                a is MimePart part ? part.FileName ?? "(no name)" : a is MessagePart ? "(attached email)" : "(attachment)",
                a.ContentDisposition?.Size))
            .ToList();
        return new EmailPreview(
            message.From.ToString(),
            message.To.ToString(),
            message.Cc.ToString(),
            message.Date == DateTimeOffset.MinValue ? null : message.Date,
            message.Subject,
            message.TextBody ?? HtmlToPlainText(message.HtmlBody),
            attachments);
    }

    private static EmailPreview ReadMsg(Stream stream)
    {
        using var message = new MsgReader.Outlook.Storage.Message(stream);
        string Recipients(MsgReader.Outlook.RecipientType type) => string.Join(", ", message.Recipients
            .Where(r => r.Type == type)
            .Select(r => string.IsNullOrWhiteSpace(r.DisplayName) || r.DisplayName == r.Email ? r.Email : $"{r.DisplayName} <{r.Email}>"));
        var attachments = message.Attachments
            .Select(a => a switch
            {
                MsgReader.Outlook.Storage.Attachment file => new EmailAttachment(file.FileName ?? "(no name)", file.Data?.LongLength),
                MsgReader.Outlook.Storage.Message inner => new EmailAttachment((inner.Subject ?? "(attached email)") + ".msg", null),
                _ => new EmailAttachment("(attachment)", null),
            })
            .ToList();
        var sender = message.Sender is { } s
            ? string.IsNullOrWhiteSpace(s.DisplayName) || s.DisplayName == s.Email ? s.Email : $"{s.DisplayName} <{s.Email}>"
            : null;
        return new EmailPreview(
            sender ?? string.Empty,
            Recipients(MsgReader.Outlook.RecipientType.To),
            Recipients(MsgReader.Outlook.RecipientType.Cc),
            message.SentOn,
            message.Subject,
            !string.IsNullOrWhiteSpace(message.BodyText) ? message.BodyText : HtmlToPlainText(message.BodyHtml),
            attachments);
    }

    /// <summary>An HTML body shown as text: no HTML from an email is ever rendered (no scripts, no remote images).</summary>
    private static string? HtmlToPlainText(string? html)
        => string.IsNullOrWhiteSpace(html) ? null : new HtmlToText().Convert(html);
}

public sealed record EmailPreview(
    string From,
    string To,
    string Cc,
    DateTimeOffset? Date,
    string? Subject,
    string? Body,
    IReadOnlyList<EmailAttachment> Attachments);

public sealed record EmailAttachment(string FileName, long? SizeBytes);
