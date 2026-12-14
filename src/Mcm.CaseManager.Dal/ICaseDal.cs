namespace Mcm.CaseManager.Dal;

/// <summary>
/// Cases. Every method filters by case-level access in SQL for the current user
/// (requirements CASE-8, SEC-2): a case the user may not see is never returned.
/// </summary>
public interface ICaseDal
{
    /// <summary>Cases the current user may see, newest first.</summary>
    Task<IReadOnlyList<CaseSummaryData>> ListVisibleAsync(CancellationToken ct = default);

    /// <summary>One case, or null if it doesn't exist or the current user may not see it.</summary>
    Task<CaseSummaryData?> GetVisibleAsync(Guid caseId, CancellationToken ct = default);
}

public sealed record CaseSummaryData(
    Guid Id,
    string Number,
    string Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    string? LeadDisplayName,
    bool CanEdit);
