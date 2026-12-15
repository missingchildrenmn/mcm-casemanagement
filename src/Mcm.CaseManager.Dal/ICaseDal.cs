namespace Mcm.CaseManager.Dal;

/// <summary>
/// Cases. Every method filters by case-level access in SQL for the current user
/// (requirements CASE-8, SEC-2): a case the user may not see is never returned. Changing
/// assignments needs the Director role, checked in SQL.
/// </summary>
public interface ICaseDal
{
    /// <summary>Cases the current user may see, newest first.</summary>
    Task<IReadOnlyList<CaseSummaryData>> ListVisibleAsync(CancellationToken ct = default);

    /// <summary>One case, or null if it doesn't exist or the current user may not see it.</summary>
    Task<CaseSummaryData?> GetVisibleAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>The case record (CASE-3), or null if it doesn't exist or the user may not see it.</summary>
    Task<CaseDetailData?> GetAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>Saves the key dates; needs edit access to the case.</summary>
    Task<long> UpdateAsync(CaseUpdateData update, CancellationToken ct = default);

    /// <summary>
    /// The case timeline (CASE-9), oldest first: opening, status and category changes, closure
    /// requests, activities, files, tasks, consent forms and publicity. Activities, files and tasks
    /// the user may not see are left out. Null if the case doesn't exist or the user may not see it.
    /// </summary>
    Task<IReadOnlyList<CaseTimelineData>?> GetTimelineAsync(Guid caseId, CancellationToken ct = default);

    // --- Assignments (Directors, CASE-8, CASE-26) ---

    /// <summary>Active users with the case worker role, and whether each is already on the case.</summary>
    Task<IReadOnlyList<AssignmentCandidateData>> ListCandidatesAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>
    /// Assigns a user with edit or read-only access. The first edit assignment of an open case
    /// without a lead becomes the lead (CASE-26); <paramref name="makeLead"/> makes this one the lead.
    /// </summary>
    Task<Guid> AssignAsync(Guid caseId, Guid userId, string access, bool makeLead, CancellationToken ct = default);

    /// <summary>
    /// Ends an assignment (kept, with its end time). Ending the lead of an open case that keeps
    /// other assignments needs <paramref name="newLeadAssignmentId"/>, an edit assignment.
    /// </summary>
    Task EndAssignmentAsync(Guid caseId, Guid assignmentId, Guid? newLeadAssignmentId, CancellationToken ct = default);

    /// <summary>Makes an edit assignment the lead (CASE-26).</summary>
    Task SetLeadAsync(Guid caseId, Guid assignmentId, CancellationToken ct = default);

    /// <summary>Changes edit or read-only access; the lead keeps edit access.</summary>
    Task SetAccessAsync(Guid caseId, Guid assignmentId, string access, CancellationToken ct = default);
}

public static class CaseAccess
{
    public const string Edit = "edit";
    public const string Read = "read";
}

/// <summary>What a timeline entry is about; also says which page <see cref="CaseTimelineData.LinkId"/> opens.</summary>
public static class CaseTimelineKinds
{
    public const string Case = "case";
    public const string Status = "status";
    public const string Category = "category";
    public const string Closure = "closure";
    public const string Activity = "activity";
    public const string File = "file";
    public const string Task = "task";
    public const string Consent = "consent";
    public const string Publicity = "publicity";
    public const string Referral = "referral";
    public const string Finding = "finding";

    // An inquiry's timeline (TIP-10) also has these.
    public const string Inquiry = "inquiry";
    public const string Type = "type";
    public const string Verification = "verification";
    public const string TipCase = "tip_case";
}

/// <param name="At">When it happened, in UTC; for <paramref name="DateOnly"/> entries the start of that day in America/Chicago (listed after that day's timed entries).</param>
/// <param name="DateOnly">The record holds a date without a time (a form's signing date, publicity dates).</param>
/// <param name="LinkId">The record to open, by <paramref name="Kind"/>; null when there is nothing to open.</param>
public sealed record CaseTimelineData(
    DateTimeOffset At,
    bool DateOnly,
    string Kind,
    string Title,
    string? Detail,
    string? Who,
    Guid? LinkId);

public sealed record CaseSummaryData(
    Guid Id,
    string Number,
    string Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    string? LeadDisplayName,
    bool CanEdit);

public sealed record CaseDetailData(
    Guid Id,
    string Number,
    string Status,
    DateTime OpenedAt,
    DateTime? ClosedAt,
    string OpeningCategory,
    string CurrentCategory,
    Guid CurrentCategoryId,
    string? ClosingCategory,
    DateOnly? MissingSince,
    DateOnly? ReportedOn,
    DateOnly? LocatedOn,
    string? ClosureReason,
    Guid? InquiryId,
    string? InquiryNumber,
    bool CanEdit,
    bool IsDirector,
    long Version,
    IReadOnlyList<CaseAssignmentData> Assignments,
    IReadOnlyList<CaseStatusChangeData> StatusHistory,
    // HIST-1: entered from MCM's paper files.
    bool BackEntered = false);

public sealed record CaseAssignmentData(
    Guid Id,
    Guid UserId,
    string UserName,
    string Access,
    bool IsLead,
    DateTime AssignedAt,
    string? AssignedBy,
    DateTime? EndedAt);

public sealed record CaseStatusChangeData(
    string? FromStatus,
    string ToStatus,
    string? Reason,
    DateTime ChangedAt,
    string? ChangedBy);

public sealed record CaseUpdateData(Guid Id, long Version, DateOnly? MissingSince, DateOnly? ReportedOn, DateOnly? LocatedOn);

/// <param name="PersonId">The user's own person record (PER-12), for skills, languages and screenings.</param>
/// <param name="Relationships">
/// TEAM-7: their recorded relationships (PER-7) with the case's participants, such as "parent of Alex
/// Example"; an empty string for one the Director may not read (a relationship on their own record).
/// </param>
/// <param name="RelatedPersonIds">The participants the readable relationships name, for the access log.</param>
public sealed record AssignmentCandidateData(
    Guid UserId,
    string Name,
    Guid? PersonId,
    IReadOnlyList<string> Skills,
    IReadOnlyList<string> Languages,
    bool IsAssigned,
    IReadOnlyList<string> CaseRoles,
    IReadOnlyList<string> Relationships,
    IReadOnlyList<Guid> RelatedPersonIds);
