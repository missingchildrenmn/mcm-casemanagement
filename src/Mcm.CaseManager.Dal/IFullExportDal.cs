namespace Mcm.CaseManager.Dal;

/// <summary>
/// ADM-3: the full export of all data, records and files, in open formats (CSV and the files
/// as they were uploaded), so MCM is never locked in. Every check is made in SQL.
/// </summary>
public interface IFullExportDal
{
    /// <summary>Why the user may not make a full export, or null when they may.</summary>
    Task<string?> RefusalAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether the export would include records the app otherwise hides from the user (their own
    /// person record, a case they take part in, their own team or PEP file). Allowed, but said on
    /// the page and recorded in the access log. False for a user who may not export.
    /// </summary>
    Task<bool> IncludesHiddenAsync(CancellationToken ct = default);

    /// <summary>
    /// Writes every table as <c>data/schema.table.csv</c> and every file as
    /// <c>files/document-id/file name</c>, all from one consistent snapshot, through
    /// <paramref name="createEntry"/> (which returns a stream the caller's archive owns; this
    /// method disposes it). Checks again that the user may export, then calls
    /// <paramref name="starting"/> before anything is written, with whether the snapshot holds
    /// records hidden from the user elsewhere (see <see cref="IncludesHiddenAsync"/>), so the
    /// caller can log the export.
    /// </summary>
    Task<FullExportManifest> ExportAsync(Func<string, Stream> createEntry, Func<bool, Task>? starting = null,
        CancellationToken ct = default);
}

public static class FullExportValues
{
    /// <summary>
    /// Left out on purpose: sign-in secrets and keys (no use outside this deployment, and a risk
    /// in a copy), access codes, and the file bytes' storage table (the files are exported as files).
    /// </summary>
    public static readonly IReadOnlyList<string> Excluded =
        ["mcm.data_protection_key", "mcm.user_credential", "mcm.access_code", "mcm.document_chunk"];
}

/// <param name="Tables">Tables exported, as schema.table.</param>
/// <param name="Files">Files exported.</param>
/// <param name="MissingFiles">Documents with no stored bytes (no entry in files/).</param>
/// <param name="IncludesHidden">It holds records hidden from the user elsewhere in the app (their own).</param>
public sealed record FullExportManifest(
    IReadOnlyList<string> Tables, int Files, IReadOnlyList<Guid> MissingFiles, DateTimeOffset SnapshotAt, bool IncludesHidden = false);
