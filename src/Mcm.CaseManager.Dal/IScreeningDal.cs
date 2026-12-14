namespace Mcm.CaseManager.Dal;

/// <summary>
/// Screenings (TEAM-17 to TEAM-20) and reference letters (TEAM-22, TEAM-23) of MCM's own team
/// members. Directors only, never on their own record; the person sees only whether their own
/// screenings are current or due. All checked in SQL.
/// </summary>
public interface IScreeningDal
{
    /// <summary>A person's screenings and references in full, or null if the user may not see them.</summary>
    Task<ScreeningRecordsData?> GetForPersonAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Directors only, not on their own record: refuses before any change is made.</summary>
    Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default);

    Task<Guid> InsertScreeningAsync(Guid personId, PersonScreeningData screening, CancellationToken ct = default);

    Task UpdateScreeningAsync(Guid personId, PersonScreeningData screening, CancellationToken ct = default);

    Task DeleteScreeningAsync(Guid personId, Guid id, long version, CancellationToken ct = default);

    Task<Guid> InsertReferenceAsync(Guid personId, PersonReferenceData reference, CancellationToken ct = default);

    Task UpdateReferenceAsync(Guid personId, PersonReferenceData reference, CancellationToken ct = default);

    Task DeleteReferenceAsync(Guid personId, Guid id, long version, CancellationToken ct = default);

    /// <summary>Active screening types, with their standard validity.</summary>
    Task<IReadOnlyList<ScreeningTypeData>> ListTypesAsync(CancellationToken ct = default);

    /// <summary>The screening overview (TEAM-20, TEAM-23), Directors only.</summary>
    Task<ScreeningOverviewData> GetOverviewAsync(ScreeningOverviewCriteria criteria, CancellationToken ct = default);

    /// <summary>Screenings expiring soon or expired, for a Director's My work (TEAM-20).</summary>
    Task<IReadOnlyList<ExpiringTrainingData>> ListExpiringAsync(CancellationToken ct = default);

    /// <summary>
    /// The signed-in user's own screenings, as current or due only (TEAM-18), or null if their
    /// user isn't linked to a person record.
    /// </summary>
    Task<IReadOnlyList<OwnScreeningData>?> GetOwnStandingAsync(CancellationToken ct = default);
}

/// <summary>How a screening stands. Pending and needs-review come from its status; the rest from its expiry.</summary>
public static class ScreeningStanding
{
    public const string Current = TrainingStatus.Current;
    public const string Expiring = TrainingStatus.Expiring;
    public const string Expired = TrainingStatus.Expired;
    public const string Missing = TrainingStatus.Missing;
    public const string Pending = "pending";
    public const string NeedsReview = "needs_review";

    /// <summary>An earlier screening of the same type, since redone: kept as history.</summary>
    public const string Replaced = TrainingStatus.Replaced;

    /// <summary>The standings the overview filters on.</summary>
    public static readonly IReadOnlyList<string> All = [Current, Expiring, Expired, Pending, NeedsReview, Missing];

    /// <summary>Whether a standing counts as current for the person's own view (TEAM-18).</summary>
    public static bool IsCurrent(string standing) => standing is Current or Expiring;
}

/// <summary>The status a Director records on a screening (TEAM-17).</summary>
public static class ScreeningStatus
{
    public const string Pending = "pending";
    public const string Cleared = "cleared";
    public const string NeedsReview = "needs_review";
    public const string Expired = "expired";

    public static readonly IReadOnlyList<string> All = [Pending, Cleared, NeedsReview, Expired];
}

public sealed record ScreeningRecordsData(
    IReadOnlyList<PersonScreeningData> Screenings, IReadOnlyList<PersonReferenceData> References, int ExpectedReferences);

/// <param name="Standing">One of <see cref="ScreeningStanding"/>, as loaded.</param>
public sealed record PersonScreeningData(
    Guid Id, Guid ScreeningTypeId, string TypeName, string? Provider, DateOnly? RequestedOn, DateOnly? CompletedOn,
    string Status, DateOnly? ExpiresOn, string? ExpiryReason, string? Notes,
    string Standing = ScreeningStanding.Pending, int FileCount = 0, long Version = 0, int? ValidityMonths = null);

public sealed record PersonReferenceData(
    Guid Id, string RefereeName, string? Relationship, string? Contact, DateOnly? ReceivedOn, DateOnly? CheckedOn,
    string? CheckedByName, string? Notes, int FileCount = 0, long Version = 0);

public sealed record ScreeningTypeData(Guid Id, string Name, string? Definition, int? ValidityMonths, bool Required);

/// <param name="Standing">One of <see cref="ScreeningStanding.All"/>, or null for any.</param>
/// <param name="NeedsAttention">Only people with something flagged (true), or with nothing flagged (false), or both (null).</param>
public sealed record ScreeningOverviewCriteria(string? Name, string? Standing, bool? NeedsAttention);

public sealed record ScreeningOverviewData(IReadOnlyList<ScreeningOverviewRowData> Rows, int ExpectedReferences);

/// <summary>
/// One row of the overview: a team member and one screening type (their latest of it), or, for
/// someone with no screening at all, a row with no type.
/// </summary>
public sealed record ScreeningOverviewRowData(
    Guid PersonId, string PersonName, Guid? ScreeningTypeId, string? TypeName, string Standing,
    DateOnly? CompletedOn, DateOnly? ExpiresOn, int ReferenceCount, bool PersonNeedsAttention);

/// <param name="IsCurrent">Current (or expiring soon) rather than due.</param>
public sealed record OwnScreeningData(string TypeName, bool IsCurrent);
