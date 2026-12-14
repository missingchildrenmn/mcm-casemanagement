namespace Mcm.CaseManager.Dal;

/// <summary>
/// A tip's cases (TIP-5, TIP-6, TIP-8, TIP-13). Attaching and detaching follow
/// <c>mcm.can_attach_tip</c>; every attach and detach is in the change log.
/// </summary>
public interface ITipCaseDal
{
    /// <summary>The tip's cases: those the user may see, and a count of the rest; null if the user can't see the tip.</summary>
    Task<TipCasesData?> GetAsync(Guid tipId, CancellationToken ct = default);

    /// <summary>
    /// Attaches the tip to the case and alerts the case's assigned case workers and its Directors,
    /// with a task for the lead to review it (TIP-6). Attaching it again does nothing.
    /// </summary>
    Task AttachAsync(Guid tipId, Guid caseId, CancellationToken ct = default);

    Task DetachAsync(Guid tipId, Guid caseId, CancellationToken ct = default);
}

/// <param name="InWindow">The tip is within its intake window (TIP-12).</param>
/// <param name="OtherCases">Cases it is attached to that the user can't see (TIP-13: "ask a Director").</param>
public sealed record TipCasesData(Guid TipId, bool InWindow, IReadOnlyList<TipCaseData> Cases, int OtherCases);

/// <param name="CanSee">The user may open the case; otherwise it is shown only because they may detach it during the window.</param>
/// <param name="CanDetach">The user may detach it from this case (TIP-8).</param>
public sealed record TipCaseData(Guid CaseId, string Number, string Status, string? AttachedByName, DateTimeOffset AttachedAt, bool CanSee, bool CanDetach);
