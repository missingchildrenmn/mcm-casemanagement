namespace Mcm.CaseManager.Dal;

/// <summary>
/// The description, history and last-seen part of MCM's intake form (CASE-1), which the
/// missing-person profile (CASE-5) shares: filled in on an inquiry's intake form, it becomes the
/// profile when the intake is accepted. Everything is as reported; null is not asked or not known.
/// </summary>
public sealed record MissingPersonDetails
{
    public string? Sex { get; init; }
    public string? GenderIdentity { get; init; }
    public string? Complexion { get; init; }
    public string? RaceEthnicity { get; init; }
    public string? TribalAffiliation { get; init; }
    public string? Height { get; init; }
    public string? Weight { get; init; }
    public string? Build { get; init; }
    public string? Hair { get; init; }
    public string? Eyes { get; init; }
    public string? LastSeenText { get; init; }
    public string? Glasses { get; init; }
    public string? ContactLenses { get; init; }
    public string? Braces { get; init; }
    public string? Retainer { get; init; }
    public string? PhotoAvailable { get; init; }
    public string? Dental { get; init; }
    public string? TattoosPiercings { get; init; }
    public string? ScarsBirthmarks { get; init; }
    public string? DistinguishingFeatures { get; init; }
    public string? Clothing { get; init; }
    public string? LastSeenLocation { get; init; }
    public string? WithSomeone { get; init; }
    public string? LikelyWithNow { get; init; }
    public string? HighRiskActivity { get; init; }
    public string? MissingBefore { get; init; }
    public string? RiskNotes { get; init; }
    public string? AbuseHistory { get; init; }
    public string? DrugsAlcohol { get; init; }
    public string? School { get; init; }
    public string? Associates { get; init; }
    public string? AssociatesCriminal { get; init; }
    public string? Circumstances { get; init; }

    /// <summary>When last seen, as stored (UTC).</summary>
    public DateTime? LastSeenUtc { get; init; }

    /// <summary>When last seen, when the date and the time are both known.</summary>
    public DateTimeOffset? LastSeenAt
    {
        get => LastSeenUtc is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
        init => LastSeenUtc = value?.UtcDateTime;
    }

    public static readonly MissingPersonDetails None = new();
}
