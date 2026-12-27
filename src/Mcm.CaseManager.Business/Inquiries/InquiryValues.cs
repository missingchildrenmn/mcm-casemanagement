namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>The fixed value lists for inquiries and activities, as stored, with display names.</summary>
public static class InquiryValues
{
    public const string TypeUnclassified = "unclassified";
    public const string TypeHelpRequest = "help_request";
    public const string TypeIntake = "intake";
    public const string TypeTip = "tip";

    /// <summary>CASE-1: the types an intake decision is recorded on.</summary>
    public static bool TakesIntakeDecision(string? typeCode) => typeCode is TypeIntake or TypeHelpRequest;

    public const string StatusOpen = "open";
    public const string StatusClosed = "closed";

    public static readonly IReadOnlyList<(string Value, string Display)> Channels =
    [
        ("phone", "Phone"),
        ("email", "Email"),
        ("web", "Web form"),
        ("in_person", "In person"),
        ("other", "Other"),
    ];

    /// <summary>Where a fact came from (INQ-5).</summary>
    public static readonly IReadOnlyList<(string Value, string Display)> Sources =
    [
        ("caller", "Caller-reported"),
        ("documented", "Documented"),
        ("law_enforcement", "Confirmed by law enforcement"),
        ("mcm_verified", "Verified by MCM"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Priorities =
    [
        ("urgent", "Urgent"),
        ("high", "High"),
        ("normal", "Normal"),
        ("low", "Low"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Dispositions =
    [
        ("information_given", "Information given"),
        ("referred", "Referred"),
        ("intake_started", "Intake started"),
        ("insufficient_information", "Insufficient actionable information"),
        ("duplicate", "Duplicate"),
        ("out_of_scope", "Out of scope"),
        ("other", "Other"),
    ];

    /// <summary>The activity type code of a tip passed to an agency (TIP-3).</summary>
    public const string ActivityPassedToAgency = "passed_to_agency";

    /// <summary>How a tip was passed to an agency (TIP-3).</summary>
    public static readonly IReadOnlyList<(string Value, string Display)> AgencyMethods =
    [
        ("phone", "Phone"),
        ("email", "Email"),
        ("online_form", "Online form"),
        ("in_person", "In person"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Verification =
    [
        ("unverified", "Unverified"),
        ("corroborated", "Corroborated"),
        ("verified", "Verified"),
        ("discounted", "Discounted"),
        ("could_not_verify", "Could not be verified"),
    ];

    public static string Display(IReadOnlyList<(string Value, string Display)> list, string? value)
        => People.PersonValues.Display(list, value);
}
