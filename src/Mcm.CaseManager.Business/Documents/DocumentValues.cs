namespace Mcm.CaseManager.Business.Documents;

/// <summary>File types, classifications and the rules on what can be uploaded and shown.</summary>
public static class DocumentValues
{
    public const string Standard = "standard";
    public const string Sensitive = "sensitive";

    /// <summary>
    /// Accepts the record kinds a file can be added on: those of a task, plus a team member's
    /// training, screening or reference (certificate copies, results and letters).
    /// </summary>
    public static string CheckKind(string kind)
        => Dal.RecordRef.IsTeamKind(kind) ? kind : Tasks.TaskValues.CheckLinkKind(kind);

    public static readonly IReadOnlyList<(string Value, string Display)> Classifications =
    [
        (Standard, "Standard"),
        (Sensitive, "Sensitive"),
    ];

    /// <summary>
    /// Program and script files are refused (DOC-5), here by name and in the data layer by content; the data layer also has every upload scanned for malware.
    /// Checked on the file name's extension.
    /// </summary>
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".com", ".bat", ".cmd", ".msi", ".msp", ".scr", ".pif", ".cpl", ".ps1", ".psm1",
        ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".jar", ".sh", ".app", ".lnk", ".reg",
        ".apk", ".dmg", ".pkg", ".iso", ".html", ".htm", ".svg", ".xhtml", ".xht", ".shtml", ".mht", ".mhtml",
        ".py", ".pyw", ".rb", ".pl", ".php", ".vb", ".wsc", ".msc", ".ps1xml", ".psd1", ".appx", ".msix",
        ".appxbundle", ".msixbundle", ".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".pptm", ".potm", ".ppam",
        ".sldm", ".deb", ".rpm", ".run", ".bin", ".gadget", ".inf", ".application",
    };

    /// <summary>
    /// The content type is decided here from the file name, never taken from the browser, so a
    /// file is always served as what its name says (with nosniff).
    /// </summary>
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".heic"] = "image/heic",
        [".heif"] = "image/heif",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain",
        [".eml"] = "message/rfc822",
        [".msg"] = "application/vnd.ms-outlook",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".rtf"] = "application/rtf",
        [".csv"] = "text/csv",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".wav"] = "audio/wav",
        [".mp4"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".zip"] = "application/zip",
    };

    /// <summary>Types the browser shows itself and that can't run script: shown inline (DOC-2).</summary>
    private static readonly HashSet<string> Inline = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp", "application/pdf", "text/plain",
    };

    public static bool IsBlocked(string fileName) => Blocked.Contains(Path.GetExtension(fileName));

    public static string ContentTypeFor(string fileName)
        => Types.TryGetValue(Path.GetExtension(fileName), out var type) ? type : "application/octet-stream";

    public static bool IsShownInline(string contentType) => Inline.Contains(contentType);

    public static bool IsImage(string contentType) => contentType.StartsWith("image/", StringComparison.Ordinal) && IsShownInline(contentType);

    public static bool IsPdf(string contentType) => contentType == "application/pdf";

    public static bool IsEmail(string contentType) => contentType is "message/rfc822" or "application/vnd.ms-outlook";

    /// <summary>
    /// A family's KidsIdKit export (DOC-6): the app saves it as KidsIdKitExport.xml (a phone or
    /// browser may add a number when saving it twice). Its content is encrypted with the family's
    /// PIN, so it is kept as a file; the app never reads it.
    /// </summary>
    public static bool IsKidsIdKitExport(string fileName)
        => Path.GetExtension(fileName).Equals(".xml", StringComparison.OrdinalIgnoreCase)
           && Path.GetFileName(fileName).StartsWith("KidsIdKitExport", StringComparison.OrdinalIgnoreCase);

    /// <summary>The description a KidsIdKit export gets when none is typed.</summary>
    public const string KidsIdKitExportDescription =
        "KidsIdKit export from the family. It is encrypted with the family's PIN: kept as received, and only the KidsIdKit app can open it with that PIN.";

    /// <summary>A file name safe to store and to put in a header: no path, no control characters.</summary>
    public static string CleanFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        name = new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        return string.IsNullOrEmpty(name) ? "file" : name.Length > 255 ? name[..255] : name;
    }

    /// <summary>A size as shown, for example 2.4 MB.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
