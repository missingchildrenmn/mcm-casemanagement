namespace Mcm.CaseManager.Dal;

/// <summary>
/// A case's category changes (CASE-14), tags (CASE-15, CASE-16), closure requests (CASE-7,
/// CASE-13, CASE-23) and reopening. Reading needs <c>mcm.can_see_case</c>, changing needs
/// <c>mcm.can_edit_case</c>; deciding a closure needs a Director who may manage the case. All
/// checked in SQL.
/// </summary>
public interface ICaseStatusDal
{
    Task<CaseStatusDetailsData?> GetAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>Changes the current category of an open case, with a reason (CASE-14).</summary>
    Task ChangeCategoryAsync(Guid caseId, Guid toCategoryId, string reason, CancellationToken ct = default);

    Task AddTagAsync(Guid caseId, Guid tagId, CancellationToken ct = default);

    Task RemoveTagAsync(Guid caseId, Guid tagId, CancellationToken ct = default);

    /// <summary>
    /// Asks to close an open case, removing the tags unticked on the checklist (CASE-23). The
    /// case closes at once when the approval setting is off or the user is a Director who may
    /// manage the case; otherwise the request waits for a Director (CASE-7). A back-entered case
    /// closes at once on the day its paper file gives (HIST-1), with no closing tasks.
    /// </summary>
    Task<ClosureResult> RequestClosureAsync(ClosureRequestData request, CancellationToken ct = default);

    /// <summary>A Director approves (closing the case) or declines a waiting request.</summary>
    Task DecideClosureAsync(Guid caseId, Guid requestId, bool approve, string? note, CancellationToken ct = default);

    /// <summary>Reopens a closed case, with a reason (CASE-7).</summary>
    Task ReopenAsync(Guid caseId, string reason, CancellationToken ct = default);
}

public sealed record CaseStatusDetailsData(
    IReadOnlyList<CaseTagData> Tags,
    IReadOnlyList<CategoryChangeData> CategoryChanges,
    IReadOnlyList<ClosureRequestSummaryData> ClosureRequests,
    bool ClosureNeedsApproval,
    bool CanDecide,
    bool CanReopen);

/// <summary>A tag on the case, now or before (removed tags stay in the history, CASE-16).</summary>
public sealed record CaseTagData(
    Guid Id, Guid TagId, string Path, string? Definition, DateTime AddedAt, string? AddedBy, DateTime? RemovedAt, string? RemovedBy);

public sealed record CategoryChangeData(string FromCategory, string ToCategory, string Reason, DateTime ChangedAt, string? ChangedBy);

public sealed record ClosureRequestSummaryData(
    Guid Id, DateTime RequestedAt, string? RequestedBy, string Reason, Guid ClosingCategoryId, string ClosingCategory,
    string? Decision, DateTime? DecidedAt, string? DecidedBy, string? DecisionNote);

/// <param name="ClosedOn">For a case back-entered from paper only, and needed there: the day the paper file says it closed (HIST-1).</param>
public sealed record ClosureRequestData(Guid CaseId, string Reason, Guid ClosingCategoryId, IReadOnlyList<Guid> RemoveTagIds, DateOnly? ClosedOn = null);

public sealed record ClosureResult(Guid RequestId, bool Closed);

public static class ClosureDecisions
{
    public const string Approved = "approved";
    public const string Declined = "declined";
}
