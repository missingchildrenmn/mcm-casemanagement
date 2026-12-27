namespace Mcm.CaseManager.Dal;

/// <summary>
/// Intakes: the intake team's assessment of an intake or a help request and its decision (CASE-1,
/// CASE-2, INQ-6). Recording one needs the intake role and an inquiry the user may see; accepting opens a
/// case with the next case number. Checked in SQL.
/// </summary>
public interface IIntakeDal
{
    /// <summary>What the intake form shows about the inquiry, or null if it can't be seen.</summary>
    Task<IntakeInquiryData?> GetInquiryAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>
    /// Records the decision. Accepting opens a case (CASE-2): the next number for today in MCM's
    /// format, the opening category, status history, and everything on the inquiry and its intake
    /// form: the people on it (as <see cref="IntakeData.People"/> says who is who), the
    /// missing-person profile, the vehicle and the police, NCIC and NCMEC numbers (INQ-6, INQ-13).
    /// </summary>
    Task<IntakeResult> RecordAsync(IntakeData intake, CancellationToken ct = default);

    /// <summary>The intakes of an inquiry, oldest first.</summary>
    Task<IReadOnlyList<IntakeSummaryData>> ListForInquiryAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>Active case categories with their definitions (CASE-12, CASE-22).</summary>
    Task<IReadOnlyList<CategoryChoiceData>> ListCategoriesAsync(CancellationToken ct = default);
}

public static class IntakeDecisions
{
    public const string Accept = "accept";
    public const string Decline = "decline";
    public const string Refer = "refer";

    public const string WrongType = "An intake decision is recorded on an intake or a help request (INQ-6). Change the inquiry's type first.";

    public const string NameNeeded = "The intake form doesn't say who is missing. Enter their name on the form, or link their person record, before accepting.";

    public static string DisplayName(string decision) => decision switch
    {
        Accept => "Accepted",
        Decline => "Declined",
        Refer => "Referred",
        _ => decision,
    };
}

public sealed record IntakeInquiryData(
    Guid Id,
    string Number,
    bool TakesDecision,
    string? AboutName,
    string? PoliceAgency,
    string? PoliceCaseNumber,
    bool HasAcceptedIntake,
    // The date of disappearance on the intake form.
    DateOnly? MissingOn = null,
    // Something is known about the missing person, but not who they are.
    bool SubjectNeeded = false,
    IReadOnlyList<IntakePersonData>? People = null);

/// <summary>Who a person on the intake form is to the case.</summary>
public static class IntakePersonKinds
{
    public const string Subject = "subject";
    public const string Requester = "requester";
    public const string Permitted = "permitted";

    public static string Role(string kind) => kind switch
    {
        Subject => ParticipantRoles.Subject,
        Requester => ParticipantRoles.ReportingParty,
        _ => ParticipantRoles.PermittedContact,
    };
}

/// <summary>
/// Someone named on the intake form who isn't linked to a person record yet: accepting the intake
/// puts them on the case, as a person already recorded or as a new one.
/// </summary>
/// <param name="ContactId">The permitted contact's row; null for the other kinds.</param>
/// <param name="CallerPersonId">For the requester: the person record the caller is linked to.</param>
public sealed record IntakePersonData(
    string Kind, Guid? ContactId, string GivenName, string FamilyName, DateTime? BirthDate, int? BirthYear,
    string? Address, string? Phone, string? Email, string? Relation,
    Guid? CallerPersonId = null, string? CallerPersonName = null);

/// <summary>Which person record someone on the form is: an existing one, or null for a new one.</summary>
public sealed record IntakePersonChoice(string Kind, Guid? ContactId, Guid? PersonId);

public sealed record IntakeData(
    Guid InquiryId,
    string Decision,
    string Reason,
    string? Assessment,
    string? ReferredTo,
    Guid? OpeningCategoryId,
    DateOnly? MissingSince,
    DateOnly? ReportedOn,
    IReadOnlyList<IntakePersonChoice>? People = null);

public sealed record IntakeResult(Guid IntakeId, Guid? CaseId, string? CaseNumber);

public sealed record IntakeSummaryData(
    Guid Id,
    DateTime AssessedAt,
    string Decision,
    string Reason,
    string? Assessment,
    string? ReferredTo,
    string? RecordedBy,
    Guid? CaseId,
    string? CaseNumber);

public sealed record CategoryChoiceData(Guid Id, string Name, string? Definition);
