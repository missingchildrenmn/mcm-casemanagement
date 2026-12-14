namespace Mcm.CaseManager.Dal;

/// <summary>
/// The limited case lookup (CASE-11, INQ-11): searches every case, whether or not the user is
/// assigned to it, and returns only what the lookup may show. It is the only query that returns
/// cases a user can't see.
/// </summary>
public interface ICaseLookupDal
{
    /// <summary>
    /// Cases whose subject's name (or another name of theirs) is like <paramref name="name"/>, or
    /// whose number or law-enforcement report number is <paramref name="reference"/> (spaces,
    /// dashes and letter case ignored). Report-number matches come first, then case numbers, then names.
    /// </summary>
    Task<IReadOnlyList<CaseLookupData>> LookupAsync(string? name, string? reference, int limit, CancellationToken ct = default);
}

/// <param name="CaseId">The case: for the access log only when <paramref name="Hidden"/>, never shown.</param>
/// <param name="Hidden">
/// The case's subject is a protected person (TEAM-8) and the user can't see the case: only "a
/// matching case exists: contact a Director" is shown, with no number or names.
/// </param>
/// <param name="MatchedOn">"police case number", "case number", "subject name" or "other name".</param>
/// <param name="CanSee">The user may open the case.</param>
public sealed record CaseLookupData(
    Guid CaseId,
    bool Hidden,
    string? Number,
    string? Status,
    string MatchedOn,
    IReadOnlyList<string> SubjectNames,
    string? LeadName,
    IReadOnlyList<string> OtherWorkers,
    IReadOnlyList<TipContactData> TipContacts,
    bool CanSee);

/// <summary>A case's tip contact (CASE-31): who they are and how to reach them at work, nothing about their part in the case.</summary>
/// <param name="WorkContacts">Their current work phone numbers and email addresses (PRO-5).</param>
public sealed record TipContactData(string Name, string? Organization, string? Title, IReadOnlyList<string> WorkContacts);
