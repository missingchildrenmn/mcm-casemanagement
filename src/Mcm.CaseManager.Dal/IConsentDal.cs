namespace Mcm.CaseManager.Dal;

/// <summary>
/// Signed consent forms on a case (PER-9, CASE-20, CASE-21, CASE-27, CASE-28). Reading needs
/// <c>mcm.can_see_case</c>, changing needs <c>mcm.can_edit_case</c>, both in SQL. Forms are never
/// deleted: one that no longer holds is withdrawn.
/// </summary>
public interface IConsentDal
{
    /// <summary>The case's forms and whether consent is on file; null when the case can't be seen.</summary>
    Task<CaseConsentsData?> ListAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>One form with what the form screen offers; null when it isn't there or the case can't be seen.</summary>
    Task<ConsentData?> GetAsync(Guid consentId, CancellationToken ct = default);

    /// <summary>What a new form on the case can name; null when the case can't be changed.</summary>
    Task<ConsentChoicesData?> GetChoicesAsync(Guid caseId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(ConsentUpdate consent, CancellationToken ct = default);

    /// <summary>
    /// Changes a form that hasn't been withdrawn. Changing who it is for, who signed it or when,
    /// their authority, or how the signature was validated (the notary block included) clears the
    /// check, which must then be made again (CASE-20, CASE-32).
    /// </summary>
    Task<long> UpdateAsync(ConsentUpdate consent, CancellationToken ct = default);

    /// <summary>
    /// Records that someone at MCM checked the form, how its signature was validated (which must
    /// be recorded first, CASE-32) and the documents attached to it. For an
    /// adult, the documents behind the signer's authority must be attached first (CASE-20).
    /// </summary>
    Task VerifyAsync(Guid caseId, Guid consentId, CancellationToken ct = default);

    /// <summary>Withdraws a form, with a note; it stops counting at once (CASE-28).</summary>
    Task WithdrawAsync(Guid caseId, Guid consentId, string note, CancellationToken ct = default);
}

public static class ConsentAuthorities
{
    public const string Parent = "parent";
    public const string Guardianship = "guardianship";
    public const string Conservatorship = "conservatorship";
    public const string PowerOfAttorney = "power_of_attorney";
    public const string CourtOrder = "court_order";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Parent, Guardianship, Conservatorship, PowerOfAttorney, CourtOrder, Other];

    /// <summary>A legal authority, as an adult's consent needs (CASE-20): anything but being a parent.</summary>
    public static bool IsLegal(string? authority) => authority is not null && authority != Parent && All.Contains(authority);

    public static string DisplayName(string? authority) => authority switch
    {
        Parent => "Parent",
        Guardianship => "Guardianship",
        Conservatorship => "Conservatorship",
        PowerOfAttorney => "Power of attorney",
        CourtOrder => "Court order",
        Other => "Other",
        _ => "—",
    };
}

/// <summary>How the signature on a consent form was validated (CASE-32).</summary>
public static class ConsentValidations
{
    /// <summary>Signed before a notary: the form's notary block is recorded.</summary>
    public const string Notary = "notary";

    /// <summary>A selfie of the signer with their government ID.</summary>
    public const string SelfieWithId = "selfie_id";

    public static readonly IReadOnlyList<string> All = [Notary, SelfieWithId];

    public static string DisplayName(string? method) => method switch
    {
        Notary => "Notarized",
        SelfieWithId => "Selfie with government ID",
        _ => "—",
    };
}

/// <summary>The notary block of a form (CASE-32).</summary>
/// <param name="CommissionExpires">Null when the notary's commission doesn't expire.</param>
public sealed record ConsentNotary(DateOnly NotarizedOn, string State, string? County, string? Name, string? Title, DateOnly? CommissionExpires);

/// <param name="HasCurrent">A current form is on file (CASE-28).</param>
/// <param name="AdultNeedsConsent">An adult subject has no current form of their own on file (CASE-21).</param>
/// <param name="ServicesWithoutConsent">The services still offered that no current form covers (CASE-28).</param>
public sealed record CaseConsentsData(IReadOnlyList<ConsentSummaryData> Consents, bool HasCurrent, bool AdultNeedsConsent,
    IReadOnlyList<string> ServicesWithoutConsent);

/// <param name="IsCurrent">Counts for the services it covers (CASE-28).</param>
/// <param name="SubjectIsAdult">The person it is for is an adult (CASE-18), so it needs documents and a check (CASE-20).</param>
public sealed record ConsentSummaryData(
    Guid Id,
    string SubjectName,
    string SignedByName,
    string Authority,
    DateOnly SignedOn,
    IReadOnlyList<string> Services,
    bool IsCurrent,
    bool SubjectIsAdult,
    int FileCount,
    DateTime? VerifiedAt,
    DateTime? WithdrawnAt,
    string? ValidationMethod,
    string? MediaRestrictions);

public sealed record ConsentData(
    Guid Id,
    Guid CaseId,
    string CaseNumber,
    Guid SubjectPersonId,
    string SubjectName,
    Guid SignedByPersonId,
    string SignedByName,
    string Authority,
    string? AuthorityNote,
    DateOnly SignedOn,
    string? Notes,
    IReadOnlyList<Guid> ServiceIds,
    string? RecordedBy,
    DateTime RecordedAt,
    string? VerifiedBy,
    DateTime? VerifiedAt,
    DateTime? WithdrawnAt,
    string? WithdrawnBy,
    string? WithdrawalNote,
    bool IsCurrent,
    bool SubjectIsAdult,
    int FileCount,
    bool CanEdit,
    long Version,
    ConsentChoicesData Choices,
    string? ValidationMethod,
    ConsentNotary? Notary,
    string? MediaRestrictions);

/// <summary>The subjects a form can be for, the people who can sign it, and the services it can cover.</summary>
public sealed record ConsentChoicesData(
    string CaseNumber,
    IReadOnlyList<ConsentPersonChoice> Subjects,
    IReadOnlyList<ConsentPersonChoice> Signers,
    IReadOnlyList<ConsentServiceChoice> Services);

/// <param name="IsAdult">For a subject: an adult (CASE-18).</param>
public sealed record ConsentPersonChoice(Guid PersonId, string Name, string? Role, bool IsAdult);

public sealed record ConsentServiceChoice(Guid Id, string Name, bool Retired);

public sealed record ConsentUpdate(
    Guid Id,
    Guid CaseId,
    Guid SubjectPersonId,
    Guid SignedByPersonId,
    string Authority,
    string? AuthorityNote,
    DateOnly SignedOn,
    string? Notes,
    IReadOnlyList<Guid> ServiceIds,
    long Version,
    string? ValidationMethod,
    ConsentNotary? Notary,
    string? MediaRestrictions);
