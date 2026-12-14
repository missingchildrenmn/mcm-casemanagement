namespace Mcm.CaseManager.Dal;

/// <summary>
/// Trainings and certifications (TEAM-13 to TEAM-16) and the compliance report (TEAM-24).
/// Details are read by Directors and the person; changed only by Directors, never on their own
/// record; both checked in SQL.
/// </summary>
public interface ITrainingDal
{
    /// <summary>A person's trainings in full, or null if the user may not see them.</summary>
    Task<IReadOnlyList<PersonTrainingData>?> GetForPersonAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Directors only, not on their own record: refuses before any change is made.</summary>
    Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default);

    Task<Guid> InsertAsync(Guid personId, PersonTrainingData training, CancellationToken ct = default);

    Task UpdateAsync(Guid personId, PersonTrainingData training, CancellationToken ct = default);

    Task DeleteAsync(Guid personId, Guid id, long version, CancellationToken ct = default);

    /// <summary>Active training types, with their kind and standard validity.</summary>
    Task<IReadOnlyList<TrainingTypeData>> ListTypesAsync(CancellationToken ct = default);

    /// <summary>Every active position with the trainings it requires.</summary>
    Task<IReadOnlyList<PositionRequirementsData>> ListRequirementsAsync(CancellationToken ct = default);

    /// <summary>Sets a position's required trainings (Directors only).</summary>
    Task SetRequirementsAsync(Guid affiliationTypeId, IReadOnlyCollection<Guid> trainingTypeIds, CancellationToken ct = default);

    /// <summary>The compliance report (Directors only), one row per person, position and required training.</summary>
    Task<IReadOnlyList<ComplianceRowData>> GetComplianceAsync(ComplianceCriteria criteria, CancellationToken ct = default);

    /// <summary>
    /// Certifications expiring soon or expired, for the user's My work: everyone's for a Director,
    /// their own for anyone else.
    /// </summary>
    Task<IReadOnlyList<ExpiringTrainingData>> ListExpiringAsync(CancellationToken ct = default);

    /// <summary>The signed-in user's own person record, if their user is linked to one.</summary>
    Task<Guid?> GetOwnPersonIdAsync(CancellationToken ct = default);

    /// <summary>The reminder period in days (TEAM-15).</summary>
    Task<int> GetReminderDaysAsync(CancellationToken ct = default);
}

public static class TrainingStatus
{
    public const string Current = "current";
    public const string Expiring = "expiring";
    public const string Expired = "expired";
    public const string Missing = "missing";

    /// <summary>An earlier record of a training the person has since renewed: kept as history.</summary>
    public const string Replaced = "replaced";

    /// <summary>The standings the compliance report filters on.</summary>
    public static readonly IReadOnlyList<string> All = [Current, Expiring, Expired, Missing];
}

public sealed record PersonTrainingData(
    Guid Id, Guid TrainingTypeId, string TypeName, string Kind, DateOnly CompletedOn, DateOnly? ExpiresOn,
    string? Issuer, string? CertificateNumber, string? Notes, string Status = TrainingStatus.Current, long Version = 0,
    int FileCount = 0);

public sealed record TrainingTypeData(Guid Id, string Name, string? Definition, string Kind, int? ValidityMonths);

public sealed record PositionRequirementsData(Guid AffiliationTypeId, string PositionName, bool IsTeam, IReadOnlyList<Guid> TrainingTypeIds, bool Retired = false);

/// <param name="Status">One of <see cref="TrainingStatus"/>, or null for any.</param>
/// <param name="InCompliance">Only people in (true) or out of (false) compliance, or null for both.</param>
public sealed record ComplianceCriteria(Guid? AffiliationTypeId, string? Name, string? Status, bool? InCompliance);

/// <param name="PersonInCompliance">Whether every requirement of every current position the person holds is current or expiring.</param>
public sealed record ComplianceRowData(
    Guid PersonId, string PersonName, Guid AffiliationTypeId, string PositionName, Guid TrainingTypeId, string TrainingName,
    string Status, DateOnly? CompletedOn, DateOnly? ExpiresOn, bool PersonInCompliance);

/// <param name="Kind">certification, or screening (TEAM-20).</param>
public sealed record ExpiringTrainingData(Guid PersonId, string PersonName, string TrainingName, DateOnly ExpiresOn, string Status,
    string Kind = "certification");
