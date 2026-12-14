namespace Mcm.CaseManager.Dal;

/// <summary>
/// The cross-case match check (LINK-2) and the Directors' possible-connections review (LINK-3,
/// LINK-6). The check itself runs in the database whenever identifiers change; this reads and
/// decides its results. Directors only.
/// </summary>
public interface IMatchDal
{
    /// <summary>Open pairs (or, with <paramref name="decided"/>, decided ones), newest first.</summary>
    Task<IReadOnlyList<MatchCandidateData>> ListAsync(bool decided, CancellationToken ct = default);

    /// <summary>Records "same person" or "not the same person" (LINK-3).</summary>
    Task DecideAsync(Guid candidateId, string decision, string? note, CancellationToken ct = default);

    /// <summary>Records "related cases" and links one case of each person (LINK-4).</summary>
    Task DecideRelatedAsync(Guid candidateId, Guid caseId, Guid otherCaseId, string reason, CancellationToken ct = default);

    /// <summary>The nightly run over every person (LINK-2); returns the pairs raised.</summary>
    Task<int> CheckAllAsync(CancellationToken ct = default);
}

public static class MatchLimits
{
    /// <summary>The most pairs the review lists at once, newest first.</summary>
    public const int List = 500;
}

public static class MatchDecisions
{
    public const string Open = "open";
    public const string SamePerson = "same_person";
    public const string RelatedCases = "related_cases";
    public const string NotSame = "not_same";
}

public sealed record MatchCandidateData(
    Guid Id,
    MatchPersonData PersonA,
    MatchPersonData PersonB,
    IReadOnlyList<string> MatchedOn,
    double NameSimilarity,
    DateTimeOffset FirstFoundAt,
    DateTimeOffset LastFoundAt,
    string Status,
    string? DecidedByName,
    DateTimeOffset? DecidedAt,
    string? Note);

/// <param name="CanSee">Whether the Director may open the person's record.</param>
/// <param name="IsTeamPerson">Has a team affiliation (LINK-6, TEAM-8): shown to Directors only.</param>
/// <param name="CanMerge">Whether the Director may merge this record (PER-6): sees it in full and it isn't their own.</param>
public sealed record MatchPersonData(
    Guid Id, string Name, DateTime? BirthDate, int? BirthYear, bool Merged, bool CanSee, bool IsTeamPerson, bool CanMerge,
    IReadOnlyList<MatchCaseData> Cases, bool DoNotDisclose = false);

public sealed record MatchCaseData(Guid CaseId, string Number, bool IsOpen, string? Category, string? Lead, string Role, bool CanSee);
