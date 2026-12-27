namespace Mcm.CaseManager.Dal;

/// <summary>
/// Publicity about a case (CASE-19, CASE-29). Reading needs <c>mcm.can_see_case</c>, changing
/// needs <c>mcm.can_edit_case</c>, approving needs a Director who may manage the case; all in
/// SQL. A type that names a service needing consent is recorded or approved only while a
/// current signed consent form covers that service (CASE-28). Never deleted: it ends.
/// </summary>
public interface IPublicityDal
{
    /// <summary>The case's publicity, running first; null when the case can't be seen.</summary>
    Task<IReadOnlyList<PublicitySummaryData>?> ListAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>One record with the types to choose from; null when it isn't there or the case can't be seen.</summary>
    Task<PublicityData?> GetAsync(Guid publicityId, CancellationToken ct = default);

    /// <summary>The case number and the types a new record can have; null when the case can't be changed.</summary>
    Task<PublicityChoicesData?> GetChoicesAsync(Guid caseId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(PublicityUpdate publicity, CancellationToken ct = default);

    Task<long> UpdateAsync(PublicityUpdate publicity, CancellationToken ct = default);

    /// <summary>A Director who may manage the case approves it (CASE-19), with consent on file when its type needs it (CASE-28).</summary>
    Task ApproveAsync(Guid caseId, Guid publicityId, CancellationToken ct = default);
}

/// <param name="Service">The service needing consent its type belongs to, if any (CASE-27).</param>
/// <param name="OpenTakeDownTaskId">A take-down task still open for it (CASE-30).</param>
public sealed record PublicitySummaryData(
    Guid Id,
    string TypeName,
    string? Service,
    string? WhereRan,
    DateOnly StartedOn,
    DateOnly? EndedOn,
    string? ApprovedBy,
    DateTime? ApprovedAt,
    int FileCount,
    Guid? OpenTakeDownTaskId);

public sealed record PublicityData(
    Guid Id,
    Guid CaseId,
    string CaseNumber,
    Guid TypeId,
    string? WhereRan,
    DateOnly StartedOn,
    DateOnly? EndedOn,
    string? ApprovedBy,
    DateTime? ApprovedAt,
    string? Source,
    string? Notes,
    string? RecordedBy,
    DateTime RecordedAt,
    int FileCount,
    bool CanEdit,
    bool CanApprove,
    long Version,
    PublicityChoicesData Choices);

/// <param name="MediaRestrictions">Limits on media use from the case's consent forms that aren't withdrawn (PER-9).</param>
public sealed record PublicityChoicesData(string CaseNumber, IReadOnlyList<PublicityTypeChoice> Types,
    IReadOnlyList<MediaRestrictionData> MediaRestrictions);

/// <param name="PersonId">The subject whose consent form gives it.</param>
/// <param name="Text">The restriction, starting with the subject's name when the case has several.</param>
public sealed record MediaRestrictionData(Guid PersonId, string Text);

/// <param name="Service">The service needing consent it belongs to, if any.</param>
/// <param name="IsPublicInformation">Shared public information: keeps its source (CASE-29).</param>
public sealed record PublicityTypeChoice(Guid Id, string Name, string? Service, bool IsPublicInformation, bool Retired);

public sealed record PublicityUpdate(
    Guid Id,
    Guid CaseId,
    Guid TypeId,
    string? WhereRan,
    DateOnly StartedOn,
    DateOnly? EndedOn,
    string? Source,
    string? Notes,
    long Version);
