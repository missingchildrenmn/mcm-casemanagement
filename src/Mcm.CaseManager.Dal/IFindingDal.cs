namespace Mcm.CaseManager.Dal;

/// <summary>
/// Background findings on one person's participation in a case (BGC-1 to BGC-6). Every query
/// goes through the case's access check; nothing outside the case reads them.
/// </summary>
public interface IFindingDal
{
    /// <summary>The participation's findings, newest check first; null when the case can't be seen.</summary>
    Task<FindingListData?> ListAsync(Guid caseId, Guid participantId, CancellationToken ct = default);

    Task<FindingData?> GetAsync(Guid findingId, CancellationToken ct = default);

    /// <summary>What a new finding on the participation starts from; null when the case can't be changed.</summary>
    Task<FindingParentData?> GetParentAsync(Guid caseId, Guid participantId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(FindingUpdate finding, CancellationToken ct = default);
    Task<long> UpdateAsync(FindingUpdate finding, CancellationToken ct = default);

    /// <summary>Who may be named as having checked: active case workers and Directors, plus <paramref name="current"/>.</summary>
    Task<IReadOnlyList<LookupData>> ListCheckersAsync(Guid? current, CancellationToken ct = default);
}

public static class FindingValues
{
    public static readonly IReadOnlySet<string> RecordTypes =
        new HashSet<string>(StringComparer.Ordinal) { "criminal_case", "arrest", "warrant", "protection_order", "registry_entry", "other" };

    public static readonly IReadOnlySet<string> MatchedOn =
        new HashSet<string>(StringComparer.Ordinal) { "name", "date_of_birth", "address", "photo", "other" };

    public static readonly IReadOnlySet<string> Confidence =
        new HashSet<string>(StringComparer.Ordinal) { "confirmed", "likely", "possible" };
}

public sealed record FindingParentData(Guid CaseId, string CaseNumber, Guid ParticipantId, string ParticipantName, string Role);

public sealed record FindingListData(FindingParentData Parent, bool CanEdit, IReadOnlyList<FindingSummaryData> Findings);

public sealed record FindingSummaryData(
    Guid Id,
    string Source,
    string RecordType,
    string? Jurisdiction,
    string? RecordNumber,
    DateOnly? RecordDate,
    string? Description,
    string? Disposition,
    IReadOnlyList<string> MatchedOn,
    string MatchConfidence,
    DateOnly CheckedOn,
    string? CheckedByName,
    int FileCount);

public sealed record FindingData(
    Guid Id,
    FindingParentData Parent,
    string Source,
    string RecordType,
    string? Jurisdiction,
    string? RecordNumber,
    DateOnly? RecordDate,
    string? Description,
    string? Disposition,
    IReadOnlyList<string> MatchedOn,
    string MatchConfidence,
    Guid? CheckedById,
    string? CheckedByName,
    DateOnly CheckedOn,
    string? Notes,
    int FileCount,
    bool CanEdit,
    long Version);

public sealed record FindingUpdate(
    Guid Id,
    Guid CaseId,
    Guid ParticipantId,
    string Source,
    string RecordType,
    string? Jurisdiction,
    string? RecordNumber,
    DateOnly? RecordDate,
    string? Description,
    string? Disposition,
    IReadOnlyList<string> MatchedOn,
    string MatchConfidence,
    Guid? CheckedById,
    DateOnly CheckedOn,
    string? Notes,
    long Version);
