namespace Mcm.CaseManager.Dal;

/// <summary>
/// People, their other names, languages and contact methods (requirements PER-1 to PER-5,
/// PER-11). Every method filters with <c>mcm.can_see_person</c> / <c>mcm.can_edit_person</c> in
/// SQL for the current user: a person the user may not see is never returned or changed.
/// </summary>
public interface IPersonDal
{
    /// <summary>One person with their children, or null if missing or not visible.</summary>
    Task<PersonData?> GetAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Inserts a person and returns the new id and row version.</summary>
    Task<(Guid Id, long Version)> InsertAsync(PersonData person, CancellationToken ct = default);

    /// <summary>
    /// Updates a person if <paramref name="person"/>'s version is still current, and returns the
    /// new version. Throws <see cref="ConcurrencyException"/> if someone else saved it first, and
    /// <see cref="RecordNotFoundException"/> if it's gone or the user may not edit it.
    /// </summary>
    Task<long> UpdateAsync(PersonData person, CancellationToken ct = default);

    Task<Guid> InsertAliasAsync(Guid personId, PersonAliasData alias, CancellationToken ct = default);
    Task UpdateAliasAsync(Guid personId, PersonAliasData alias, CancellationToken ct = default);
    Task DeleteAliasAsync(Guid personId, Guid aliasId, CancellationToken ct = default);

    Task<Guid> InsertLanguageAsync(Guid personId, PersonLanguageData language, CancellationToken ct = default);
    Task UpdateLanguageAsync(Guid personId, PersonLanguageData language, CancellationToken ct = default);
    Task DeleteLanguageAsync(Guid personId, Guid personLanguageId, CancellationToken ct = default);

    Task<Guid> InsertContactMethodAsync(Guid personId, ContactMethodData contact, CancellationToken ct = default);
    Task UpdateContactMethodAsync(Guid personId, ContactMethodData contact, CancellationToken ct = default);
    Task DeleteContactMethodAsync(Guid personId, Guid contactMethodId, CancellationToken ct = default);

    /// <summary>
    /// People matching <paramref name="query"/> by name or other name (tolerant of misspellings,
    /// accents, word order and partial input), phone (any formatting) or email, best first
    /// (PER-4).
    /// </summary>
    Task<IReadOnlyList<PersonSearchData>> SearchAsync(string query, int limit, CancellationToken ct = default);

    /// <summary>
    /// Visible people who may be the same as <paramref name="candidate"/>: a similar name or other
    /// name, plus the same date of birth (or birth year), phone or email (PER-5).
    /// </summary>
    Task<IReadOnlyList<PersonDuplicateData>> FindDuplicatesAsync(DuplicateCheckData candidate, CancellationToken ct = default);

    /// <summary>Languages in the lookup list that aren't retired, in display order.</summary>
    Task<IReadOnlyList<LanguageData>> ListLanguagesAsync(CancellationToken ct = default);
}

public sealed record PersonData(
    Guid Id,
    string GivenName,
    string FamilyName,
    DateTime? BirthDate,
    int? BirthYear,
    string? Gender,
    bool InterpreterNeeded,
    string? Notes,
    long Version,
    IReadOnlyList<PersonAliasData> Aliases,
    IReadOnlyList<PersonLanguageData> Languages,
    IReadOnlyList<ContactMethodData> ContactMethods,
    bool ClientDataVisible = true,
    bool CanEdit = true,
    bool DoNotDisclose = false,
    string? DoNotDiscloseReason = null);

public sealed record PersonAliasData(Guid Id, string Name, string Kind);

public sealed record PersonLanguageData(
    Guid Id, Guid LanguageId, string LanguageName, bool IsPrimary, bool CanInterpret, string? Notes);

public sealed record ContactMethodData(
    Guid Id,
    string Kind,
    string Value,
    string Safety,
    string? Instructions,
    bool IsPreferred,
    bool IsCurrent,
    Guid? PersonOrganizationId = null);

public sealed record LanguageData(Guid Id, string Name);

public sealed record PersonSearchData(
    Guid Id,
    string GivenName,
    string FamilyName,
    DateTime? BirthDate,
    int? BirthYear,
    string? PrimaryLanguage,
    bool InterpreterNeeded,
    string MatchedOn,
    string? MatchedText,
    double Score,
    bool IsPep = false,
    bool DoNotDisclose = false);

public sealed record DuplicateCheckData(
    Guid? ExcludePersonId,
    IReadOnlyList<string> Names,
    DateTime? BirthDate,
    int? BirthYear,
    IReadOnlyList<string> Phones,
    IReadOnlyList<string> Emails,
    // Also people who only have (nearly) the same name, when little else is known.
    bool NameAlone = false);

public sealed record PersonDuplicateData(
    Guid Id,
    string GivenName,
    string FamilyName,
    DateTime? BirthDate,
    int? BirthYear,
    double NameScore,
    string Reasons,
    bool IsPep = false,
    bool DoNotDisclose = false);

/// <summary>Someone else saved the record after it was read (data-model.md "Conventions").</summary>
public sealed class ConcurrencyException(string message) : Exception(message);

/// <summary>The record doesn't exist, or the current user may not see or change it.</summary>
public sealed class RecordNotFoundException(string message) : Exception(message);

/// <summary>The change isn't allowed for a reason the message explains to the user.</summary>
public sealed class ChangeRefusedException(string message) : Exception(message);
