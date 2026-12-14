namespace Mcm.CaseManager.Dal;

/// <summary>
/// Intakes: the intake team's assessment of a help request and its decision (CASE-1, CASE-2,
/// INQ-6). Recording one needs the intake role and an inquiry the user may see; accepting opens a
/// case with the next case number. Checked in SQL.
/// </summary>
public interface IIntakeDal
{
    /// <summary>What the intake form shows about the inquiry, or null if it can't be seen.</summary>
    Task<IntakeInquiryData?> GetInquiryAsync(Guid inquiryId, CancellationToken ct = default);

    /// <summary>
    /// Records the decision. Accepting opens a case (CASE-2): the next number for today in MCM's
    /// format, the opening category, status history, and the inquiry's police case number as
    /// the case's law-enforcement reference once references exist (INQ-6).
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
    bool IsHelpRequest,
    string? AboutName,
    string? PoliceAgency,
    string? PoliceCaseNumber,
    bool HasAcceptedIntake);

public sealed record IntakeData(
    Guid InquiryId,
    string Decision,
    string Reason,
    string? Assessment,
    string? ReferredTo,
    Guid? OpeningCategoryId,
    DateOnly? MissingSince,
    DateOnly? ReportedOn);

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
