namespace Mcm.CaseManager.Dal;

/// <summary>
/// Referrals (REF-1) on a case or an inquiry: seen and changed with it
/// (<c>mcm.can_see_referral</c>, <c>mcm.can_edit_referral</c>). Never deleted; every status
/// change is kept with who, when and a note.
/// </summary>
public interface IReferralDal
{
    /// <summary>The referrals on a case or inquiry, newest first; null if the user may not see it.</summary>
    Task<IReadOnlyList<ReferralData>?> ListAsync(RecordRef record, CancellationToken ct = default);

    /// <summary>One referral with its status history; null if it doesn't exist or the user may not see it.</summary>
    Task<ReferralData?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>The case's or inquiry's number, and whether the user may add referrals to it; null if they may not see it.</summary>
    Task<(string Number, bool CanEdit)?> GetParentAsync(RecordRef record, CancellationToken ct = default);

    Task<(Guid Id, long Version)> InsertAsync(ReferralData referral, CancellationToken ct = default);

    /// <summary>A status change is recorded in the status history with <paramref name="statusNote"/>.</summary>
    Task<long> UpdateAsync(ReferralData referral, string? statusNote, CancellationToken ct = default);

    /// <summary>
    /// Professionals with a current connection to the organization, as contact choices; and the
    /// referral's own contact if they no longer are.
    /// </summary>
    Task<IReadOnlyList<LookupData>> ListContactChoicesAsync(Guid organizationId, Guid? referralId, CancellationToken ct = default);

    /// <summary>The organizations a referral can be made to: the active ones, and a retired one the referral already has.</summary>
    Task<IReadOnlyList<LookupData>> ListOrganizationChoicesAsync(Guid? referralId, CancellationToken ct = default);
}

public static class ReferralStatuses
{
    public const string Sent = "sent";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Completed = "completed";

    public static readonly IReadOnlyList<(string Value, string Label)> All =
        [(Sent, "Sent"), (Accepted, "Accepted"), (Declined, "Declined"), (Completed, "Completed")];

    public static string DisplayName(string status) => All.FirstOrDefault(s => s.Value == status).Label ?? status;
}

public sealed record ReferralData(
    Guid Id,
    Guid? CaseId,
    Guid? InquiryId,
    string? ParentNumber,
    Guid OrganizationId,
    string? OrganizationName,
    Guid? ContactPersonId,
    string? ContactName,
    DateOnly ReferredOn,
    string? Reason,
    string Status,
    string? Outcome,
    string? RecordedByName,
    bool CanEdit,
    long Version,
    IReadOnlyList<ReferralStatusData> History);

public sealed record ReferralStatusData(string? FromStatus, string ToStatus, string? Note, DateTimeOffset ChangedAt, string? ChangedBy);
