namespace Mcm.CaseManager.Dal;

/// <summary>
/// Retention (RET-1, RET-2, RET-4, RET-7): the periods the Administrator sets, the records past
/// their period for a Director's review, and legal holds. Every check is made again in SQL.
/// </summary>
public interface IRetentionDal
{
    /// <summary>
    /// Every kind of record's period, and closed cases' period for each closing category (current
    /// ones, and retired ones with a period set). Null unless the user is an Administrator or a
    /// Director.
    /// </summary>
    Task<IReadOnlyList<RetentionPeriodData>?> GetPolicyAsync(CancellationToken ct = default);

    /// <summary>Saves the periods (Administrator only): one row per kind, or per closing category.</summary>
    Task SavePolicyAsync(IReadOnlyList<RetentionPeriodData> periods, CancellationToken ct = default);

    /// <summary>
    /// The records past their period, and the legal holds in place. Null unless the user is a
    /// Director. Records the Director can't see (TEAM-11) are counted, not listed.
    /// </summary>
    Task<RetentionReviewData?> GetReviewAsync(CancellationToken ct = default);

    /// <summary>Places a legal hold on a record a Director can see (RET-4).</summary>
    Task PlaceHoldAsync(Guid recordId, string reason, CancellationToken ct = default);

    /// <summary>Releases a legal hold (Director).</summary>
    Task ReleaseHoldAsync(Guid holdId, string? reason, CancellationToken ct = default);

    /// <summary>
    /// Applies the retention policy to records past their period: a Director's approval (RET-2).
    /// Each record is checked again in the database (due, not held, visible); a closed case is
    /// reduced to statistics, an inquiry or tip destroyed or reduced as its policy says, a team
    /// record destroyed, with what is only theirs (RET-3, RET-5, RET-8), and the change log purged,
    /// all in one transaction. Returns how many records the policy was applied to.
    /// </summary>
    /// <param name="recordIds">The records chosen.</param>
    /// <param name="actions">For each record, the action the Director confirmed; a policy changed since is refused.</param>
    Task<int> ApplyAsync(IReadOnlyList<Guid> recordIds, IReadOnlyList<string> actions, CancellationToken ct = default);
}

/// <summary>The kinds of record a retention period is set for (RET-1).</summary>
public static class RetentionKinds
{
    public const string Case = "case";
    public const string Inquiry = "inquiry";
    public const string Tip = "tip";
    public const string Screening = "screening";
    public const string Reference = "reference";
    public const string Incident = "incident";
    public const string Training = "training";

    public static readonly IReadOnlyList<string> All = [Case, Inquiry, Tip, Screening, Reference, Incident, Training];

    public const string Destroy = "destroy";
    public const string Statistics = "statistics";

    /// <summary>The longest period that can be set, in years.</summary>
    public const int MaxYears = 100;
}

/// <param name="ClosingCategoryId">For closed cases: the closing category this row is for; null for the row covering every category.</param>
/// <param name="Years">Null: kept indefinitely (for a closing category: the period for all closed cases applies).</param>
/// <param name="Action">destroy or statistics; closed cases are always statistics (RET-8).</param>
public sealed record RetentionPeriodData(
    string RecordKind, Guid? ClosingCategoryId, string? CategoryName, bool CategoryRetired, int? Years, string Action);

/// <param name="Hidden">Records past their period that this Director can't see.</param>
/// <param name="HiddenHolds">Legal holds on records this Director can't see.</param>
public sealed record RetentionReviewData(IReadOnlyList<RetentionDueData> Due, IReadOnlyList<LegalHoldData> Holds, int Hidden, int HiddenHolds);

/// <summary>A record past its period (RET-2).</summary>
/// <param name="Label">The case or inquiry number, or the team member's name and the record's type.</param>
/// <param name="AutomaticHold">Why it is held automatically (a PEP, an open related case), or null.</param>
/// <param name="PersonId">For a team member's record: the person.</param>
/// <param name="FilesKept">For a case: its files that stay because a kept record also links them (RET-5).</param>
public sealed record RetentionDueData(
    string RecordKind, Guid RecordId, string Label, Guid? PersonId, DateOnly ClockOn, DateOnly DueOn, string Action,
    string? AutomaticHold, Guid? LegalHoldId, string? LegalHoldReason, int FilesKept = 0);

/// <summary>A legal hold in place (RET-4).</summary>
public sealed record LegalHoldData(
    Guid Id, string RecordKind, Guid RecordId, string Label, Guid? PersonId, string Reason, DateTimeOffset PlacedAt, string PlacedBy);
