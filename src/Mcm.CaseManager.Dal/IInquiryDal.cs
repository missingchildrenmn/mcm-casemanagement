namespace Mcm.CaseManager.Dal;

/// <summary>
/// Inquiries and their detail tabs (requirements INQ-1 to INQ-10, TIP-1). Every method filters
/// with <c>mcm.can_see_inquiry</c> / <c>mcm.can_edit_inquiry</c> in SQL for the current user.
/// </summary>
public interface IInquiryDal
{
    /// <summary>One inquiry with its detail tabs and linked inquiries, or null if missing or not visible.</summary>
    Task<InquiryData?> GetAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>
    /// Inserts an inquiry, giving it the next inquiry number for the day it was received
    /// (I-YY-MMDD-NN in MCM's time zone), and records its first status.
    /// </summary>
    Task<InquiryInsertResult> InsertAsync(InquiryData inquiry, CancellationToken ct = default);

    /// <summary>
    /// Updates an inquiry if its version is still current; throws <see cref="ConcurrencyException"/>
    /// otherwise. A status change is recorded with its reason (INQ-8).
    /// </summary>
    Task<long> UpdateAsync(InquiryData inquiry, string? statusChangeReason, CancellationToken ct = default);

    Task UpsertHelpRequestAsync(Guid inquiryId, HelpRequestData data, CancellationToken ct = default);

    Task UpsertTipAsync(Guid inquiryId, TipData data, CancellationToken ct = default);

    /// <summary>
    /// Saves the intake form (INQ-13), without its contacts. Refused once the intake is accepted:
    /// what is learned after that goes on the case.
    /// </summary>
    Task UpsertIntakeFormAsync(Guid inquiryId, IntakeFormData data, CancellationToken ct = default);

    Task<Guid> InsertIntakeContactAsync(Guid inquiryId, IntakeContactData contact, CancellationToken ct = default);

    Task UpdateIntakeContactAsync(Guid inquiryId, IntakeContactData contact, CancellationToken ct = default);

    Task DeleteIntakeContactAsync(Guid inquiryId, Guid contactId, CancellationToken ct = default);

    /// <summary>
    /// TIP-2: everyone who sees the inquiry sees its form, so a protected source may not be on it
    /// as the person asking for help. Called once everything in a save is stored.
    /// </summary>
    Task EnsureSourceNotOnFormAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>Visible inquiries for a list, newest or oldest first as the list needs.</summary>
    Task<IReadOnlyList<InquiryListItemData>> ListAsync(InquiryListCriteria criteria, CancellationToken ct = default);

    /// <summary>The status changes of a visible inquiry, oldest first.</summary>
    Task<IReadOnlyList<StatusChangeData>> ListStatusHistoryAsync(Guid inquiryId, CancellationToken ct = default);

    Task<IReadOnlyList<LookupData>> ListTypesAsync(CancellationToken ct = default);

    /// <summary>Active users who work with records, for assignment and follow-up pickers.</summary>
    Task<IReadOnlyList<LookupData>> ListRecordUsersAsync(CancellationToken ct = default);

    /// <summary>TIP-10: everything done with an inquiry, oldest first; null when it can't be seen.</summary>
    Task<IReadOnlyList<CaseTimelineData>?> GetTimelineAsync(Guid inquiryId, CancellationToken ct = default);
}

public sealed record InquiryData(
    Guid Id,
    string Number,
    DateTimeOffset ReceivedAt,
    string? Channel,
    Guid TypeId,
    string? TypeCode,
    string TypeName,
    string FirstTypeName,
    DateTimeOffset RecordedAt,
    string? RecordedByName,
    string? CallerName,
    string? CallerPhone,
    Guid? CallerPersonId,
    string? CallerPersonName,
    string? AboutName,
    string? AboutAge,
    string? PoliceAgency,
    string? PoliceCaseNumber,
    string? Description,
    string? DescriptionSource,
    string Status,
    Guid? RelatedInquiryId,
    long Version,
    HelpRequestData? HelpRequest,
    TipData? Tip,
    IReadOnlyList<LinkedInquiryData> Linked,
    // TIP-2: a source-protected tip whose caller this user may not see; the caller fields are null.
    bool SourceHidden = false,
    // HIST-1: entered from a paper record, set when it is first saved; closing it uses the date received.
    bool BackEntered = false,
    IntakeFormData? IntakeForm = null);

public sealed record InquiryInsertResult(Guid Id, string Number, DateTimeOffset RecordedAt, long Version);

public sealed record HelpRequestData(
    Guid? SubjectPersonId,
    string? SubjectPersonName,
    string? LastContact,
    string? LastContactSource,
    string? EvidenceStatus,
    string? Priority,
    Guid? AssignedUserId,
    string? Disposition);

public sealed record TipData(
    DateTimeOffset? InformationAt,
    bool InformationApproximate,
    string? InformationWhenText,
    string? InformationWhere,
    bool SourceProtected,
    string Verification,
    Guid? FollowUpUserId);

/// <summary>Another inquiry from the same call (INQ-9), in either direction.</summary>
public sealed record LinkedInquiryData(Guid Id, string Number, string TypeName);

public sealed record StatusChangeData(string? FromStatus, string ToStatus, string? Reason, DateTimeOffset ChangedAt, string? ChangedByName);

public sealed record LookupData(Guid Id, string Name, string? Code);

public enum InquiryListKind
{
    /// <summary>Most recently received.</summary>
    Recent,

    /// <summary>INQ-10: not yet classified, oldest first.</summary>
    Unclassified,

    /// <summary>INQ-10: open help requests, oldest first.</summary>
    OpenHelpRequests,

    /// <summary>INQ-10: open intakes that haven't opened a case, oldest first.</summary>
    OpenIntakes,

    /// <summary>INQ-10, TIP-9: tips within the intake window not yet attached to a case, oldest first.</summary>
    NewTips,

    /// <summary>TIP-9: open tips past the intake window and attached to no case, for case workers and Directors.</summary>
    UnattachedTips,

    /// <summary>HOME-2: open inquiries the user recorded, is assigned to or follows up.</summary>
    MyOpen,

    /// <summary>HOME-1: inquiries a person made or is the subject of.</summary>
    ForPerson,
}

public sealed record InquiryListCriteria(InquiryListKind Kind, Guid? PersonId = null, int Limit = 100);

public sealed record InquiryListItemData(
    Guid Id,
    string Number,
    DateTimeOffset ReceivedAt,
    string TypeName,
    string? TypeCode,
    string Status,
    string? CallerName,
    string? AboutName,
    string? Priority,
    string? Disposition,
    bool SourceProtected,
    string? PersonRole,
    bool SourceHidden = false);
