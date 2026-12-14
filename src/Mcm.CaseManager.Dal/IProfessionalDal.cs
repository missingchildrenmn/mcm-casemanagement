namespace Mcm.CaseManager.Dal;

/// <summary>
/// Professionals (PRO-1, PRO-4 to PRO-7): a person's organization connections, the general
/// notes on them and the professional directory. Reading needs the intake role (case workers and
/// Directors have it too; reporters don't), checked in SQL. Connections change with the person
/// (<c>mcm.can_edit_person</c>); a note changes by its author or a Director. Nothing here reads
/// a case table, so the directory can't hint at a case the user can't see (PRO-7).
/// </summary>
public interface IProfessionalDal
{
    /// <summary>A person's connections and the notes on them; null if the user may not see the person.</summary>
    Task<PersonProfessionalData?> GetForPersonAsync(Guid personId, CancellationToken ct = default);

    /// <summary>One connection; null if it doesn't exist or the user may not see the person.</summary>
    Task<PersonOrganizationData?> GetConnectionAsync(Guid id, CancellationToken ct = default);

    Task<(Guid Id, long Version)> InsertConnectionAsync(PersonOrganizationData connection, CancellationToken ct = default);

    Task<long> UpdateConnectionAsync(PersonOrganizationData connection, CancellationToken ct = default);

    /// <summary>
    /// The organizations and professional types a connection can choose from: the active ones,
    /// and a retired one the connection <paramref name="connectionId"/> already has.
    /// </summary>
    Task<ConnectionChoicesData> GetChoicesAsync(Guid? connectionId, CancellationToken ct = default);

    /// <summary>Removes a connection entered by mistake; its work contact details stay as personal ones.</summary>
    Task DeleteConnectionAsync(Guid id, CancellationToken ct = default);

    Task<Guid> AddNoteAsync(Guid personId, string text, CancellationToken ct = default);

    Task UpdateNoteAsync(Guid noteId, string text, CancellationToken ct = default);

    Task DeleteNoteAsync(Guid noteId, CancellationToken ct = default);

    /// <summary>
    /// The directory (PRO-5): professionals whose name or organization matches
    /// <paramref name="query"/> (everyone when it is blank), with only their connections, work
    /// contact details and notes.
    /// </summary>
    Task<IReadOnlyList<DirectoryEntryData>> SearchDirectoryAsync(string query, int limit, CancellationToken ct = default);
}

public sealed record PersonOrganizationData(
    Guid Id,
    Guid PersonId,
    Guid OrganizationId,
    string OrganizationName,
    string OrganizationKind,
    string? Title,
    Guid? ProfessionalTypeId,
    string? ProfessionalType,
    DateOnly? FromOn,
    DateOnly? ToOn,
    long Version)
{
    /// <summary>Not ended, or ending later.</summary>
    public bool IsCurrent => ToOn is null || ToOn.Value >= McmTime.LocalDate(DateTimeOffset.UtcNow);
}

/// <param name="CanChange">The user wrote it or is a Director (PRO-6).</param>
public sealed record ProfessionalNoteData(
    Guid Id,
    string Text,
    string WrittenBy,
    DateTimeOffset WrittenAt,
    DateTimeOffset? EditedAt,
    bool CanChange);

public sealed record ConnectionChoicesData(IReadOnlyList<LookupData> Organizations, IReadOnlyList<LookupData> Types);

/// <summary>A contact method tied to an organization connection (PRO-5).</summary>
public sealed record WorkContactData(Guid PersonOrganizationId, string Kind, string Value);

/// <param name="CanEdit">The user may change the person's connections.</param>
public sealed record PersonProfessionalData(
    IReadOnlyList<PersonOrganizationData> Connections,
    IReadOnlyList<ProfessionalNoteData> Notes,
    bool CanEdit,
    ProfessionalContactsData Contacts);

/// <summary>
/// A professional's contacts (PRO-2, PRO-4), counted from what is already recorded and only over
/// what the user may see: the cases they take part in, the referrals they were the contact for,
/// and the activities they interpreted at; with the first and last dates.
/// </summary>
public sealed record ProfessionalContactsData(int Cases, int Referrals, int Activities, DateOnly? First, DateOnly? Last)
{
    public int Total => Cases + Referrals + Activities;
}

/// <param name="DoNotDisclose">PER-8: the person's whereabouts and contact details aren't shared.</param>
public sealed record DirectoryEntryData(
    Guid PersonId,
    string Name,
    IReadOnlyList<PersonOrganizationData> Connections,
    IReadOnlyList<WorkContactData> WorkContacts,
    IReadOnlyList<ProfessionalNoteData> Notes,
    bool DoNotDisclose = false);
