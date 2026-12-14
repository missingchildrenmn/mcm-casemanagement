namespace Mcm.CaseManager.Dal;

/// <summary>
/// Activities on inquiries and cases (requirements ACT-1, ACT-3). Visible and editable with
/// the record they belong to (<c>mcm.can_see_activity</c>, <c>mcm.can_edit_activity</c>).
/// There is no delete: corrections are edits, and the change log keeps the earlier text.
/// </summary>
public interface IActivityDal
{
    Task<ActivityData?> GetAsync(Guid activityId, CancellationToken ct = default);

    /// <summary>Throws <see cref="RecordNotFoundException"/> if the user can't edit the inquiry or case.</summary>
    Task<(Guid Id, long Version)> InsertAsync(ActivityData activity, CancellationToken ct = default);

    /// <summary>Throws <see cref="ConcurrencyException"/> if someone else saved it first.</summary>
    Task<long> UpdateAsync(ActivityData activity, CancellationToken ct = default);

    /// <summary>Activities on a visible inquiry, newest first.</summary>
    Task<IReadOnlyList<ActivityListItemData>> ListForInquiryAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>Activities on a visible case, newest first (ACT-1).</summary>
    Task<IReadOnlyList<ActivityListItemData>> ListForCaseAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>
    /// MCM's team members who can interpret (ACT-4), each with the languages they interpret;
    /// directory details only (TEAM-9).
    /// </summary>
    Task<IReadOnlyList<LookupData>> ListInterpretersAsync(CancellationToken ct = default);

    /// <summary>Recent visible activities on the inquiries a person made or is the subject of (HOME-1).</summary>
    Task<IReadOnlyList<ActivityListItemData>> ListRecentForPersonAsync(Guid personId, int limit, CancellationToken ct = default);

    /// <summary>
    /// Active activity types. For an inquiry, without the types that need signed consent, which
    /// are recorded only on a case (CASE-28).
    /// </summary>
    Task<IReadOnlyList<LookupData>> ListTypesAsync(bool forCase = false, CancellationToken ct = default);

    /// <summary>Organizations a tip can be passed to (TIP-3): current ones, and the activity's own.</summary>
    Task<IReadOnlyList<LookupData>> ListAgencyChoicesAsync(Guid? activityId, CancellationToken ct = default);

    /// <summary>People currently connected to an organization, and the activity's own contact.</summary>
    Task<IReadOnlyList<LookupData>> ListAgencyContactsAsync(Guid organizationId, Guid? activityId, CancellationToken ct = default);
}

public sealed record ActivityData(
    Guid Id,
    Guid? InquiryId,
    Guid? CaseId,
    string? ParentNumber,
    Guid TypeId,
    DateTimeOffset OccurredAt,
    int? DurationMinutes,
    string? Participants,
    string? Narrative,
    string? NextSteps,
    string? InformationSource,
    string? RecordedByName,
    long Version,
    string? TypeName = null,
    ActivityInterpreterData? Interpreter = null,
    ActivityAgencyData? Agency = null,
    // On a tip whose source is protected (TIP-2): a reminder when passing it on.
    bool SourceProtected = false);

/// <summary>
/// A tip passed to an agency (TIP-3): the agency, the person spoken to if known (someone
/// connected to it), how, and any reference number the agency gave.
/// </summary>
public sealed record ActivityAgencyData(
    Guid OrganizationId,
    Guid? PersonId,
    string? Method,
    string? Reference,
    string? OrganizationName = null,
    string? PersonName = null);

/// <summary>
/// An interpreter was used (ACT-4): the language, if known, and either a team member
/// (<paramref name="PersonId"/>) or an outside interpreter named in words.
/// </summary>
public sealed record ActivityInterpreterData(
    Guid? LanguageId,
    Guid? PersonId,
    string? Name,
    string? LanguageName = null,
    string? PersonName = null);

public sealed record ActivityListItemData(
    Guid Id,
    Guid? InquiryId,
    string? ParentNumber,
    string TypeName,
    DateTimeOffset OccurredAt,
    int? DurationMinutes,
    string? Narrative,
    string? NextSteps,
    string? RecordedByName);
