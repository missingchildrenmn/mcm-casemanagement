namespace Mcm.CaseManager.Dal;

/// <summary>
/// Entering past cases from MCM's paper files (HIST-1). Only a Director does it: they see every
/// case, and a back-entered case starts with nobody assigned.
/// </summary>
public interface IBackEntryDal
{
    /// <summary>
    /// Opens a back-entered case with its paper dates. It keeps its paper number when it has one
    /// (YY-MMDD-NN, not already used), and is numbered from the day it opened otherwise.
    /// </summary>
    Task<BackEnteredCaseResult> EnterCaseAsync(BackEnteredCaseData data, CancellationToken ct = default);
}

/// <param name="Number">The number on the paper file, if it has one.</param>
public sealed record BackEnteredCaseData(
    string? Number, DateOnly OpenedOn, Guid OpeningCategoryId, DateOnly? MissingSince, DateOnly? ReportedOn);

public sealed record BackEnteredCaseResult(Guid Id, string Number);
