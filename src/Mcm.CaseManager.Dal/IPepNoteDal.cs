namespace Mcm.CaseManager.Dal;

/// <summary>
/// The Directors' own material on a PEP's file: notes, with documents attached (PEP-12), and the
/// summary (PEP-13), each Directors only or shared with the file's readers (PEP-14). Every check
/// is made again in SQL.
/// </summary>
public interface IPepNoteDal
{
    /// <summary>The notes the user may see on the person's file; null when they can't see the file.</summary>
    Task<IReadOnlyList<PepNoteData>?> ListAsync(Guid personId, CancellationToken ct = default);

    /// <summary>A note, or null when the user may not see it.</summary>
    Task<PepNoteData?> GetAsync(Guid noteId, CancellationToken ct = default);

    /// <summary>Whether the user may add to the person's file (a Director who sees it).</summary>
    Task<bool> CanAddAsync(Guid personId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(PepNoteUpdate note, CancellationToken ct = default);

    Task<long> UpdateAsync(PepNoteUpdate note, CancellationToken ct = default);

    /// <summary>The file's summary as the user may see it; null when they can't see the file.</summary>
    Task<PepSummaryData?> GetSummaryAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Writes the summary. <paramref name="version"/> is 0 for a file that has none yet.</summary>
    Task<long> SaveSummaryAsync(Guid personId, string summary, string visibility, long version, CancellationToken ct = default);
}

public static class PepNoteValues
{
    public const string Shared = PepRecordValues.Shared;
    public const string DirectorsOnly = PepRecordValues.DirectorsOnly;
}

public sealed record PepNoteData(
    Guid Id,
    Guid PersonId,
    string PersonName,
    string Title,
    string? Body,
    string Visibility,
    string? WrittenByName,
    DateTimeOffset WrittenAt,
    int FileCount,
    bool CanEdit,
    long Version);

public sealed record PepNoteUpdate(Guid Id, Guid PersonId, string Title, string? Body, string Visibility, long Version);

/// <param name="Summary">The summary, or null when there is none or the user may not see it.</param>
/// <param name="Visibility">Who sees it; Directors only until a Director shares it (PEP-14).</param>
/// <param name="Version">0 when the file has no summary yet.</param>
public sealed record PepSummaryData(Guid PersonId, string? Summary, string Visibility, bool CanEdit, long Version);
