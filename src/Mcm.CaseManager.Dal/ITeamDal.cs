namespace Mcm.CaseManager.Dal;

/// <summary>
/// Affiliations (PER-12), skills (TEAM-4) and the team directory (TEAM-1 to TEAM-5). A person's
/// team details are read by anyone who can see the person and changed only by Directors
/// (TEAM-3), checked in SQL. The directory returns directory details only, never anything
/// about a person as a client.
/// </summary>
public interface ITeamDal
{
    Task<TeamDetailsData?> GetDetailsAsync(Guid personId, CancellationToken ct = default);

    Task<Guid> InsertAffiliationAsync(Guid personId, AffiliationData affiliation, CancellationToken ct = default);

    Task UpdateAffiliationAsync(Guid personId, AffiliationData affiliation, CancellationToken ct = default);

    Task DeleteAffiliationAsync(Guid personId, Guid id, CancellationToken ct = default);

    Task<Guid> InsertSkillAsync(Guid personId, PersonSkillData skill, CancellationToken ct = default);

    Task UpdateSkillAsync(Guid personId, PersonSkillData skill, CancellationToken ct = default);

    Task DeleteSkillAsync(Guid personId, Guid id, CancellationToken ct = default);

    /// <summary>Directors only: refuses before any change is made.</summary>
    Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default);

    Task<IReadOnlyList<TeamMemberData>> ListDirectoryAsync(TeamDirectoryCriteria criteria, CancellationToken ct = default);

    Task<IReadOnlyList<LookupData>> ListAffiliationTypesAsync(CancellationToken ct = default);

    Task<IReadOnlyList<LookupData>> ListSkillsAsync(CancellationToken ct = default);
}

public sealed record TeamDetailsData(
    Guid PersonId, bool IsTeamMember, IReadOnlyList<AffiliationData> Affiliations, IReadOnlyList<PersonSkillData> Skills);

public sealed record AffiliationData(
    Guid Id, Guid AffiliationTypeId, string TypeName, bool IsTeamType, DateOnly? StartedOn, DateOnly? EndedOn, string? Notes);

public sealed record PersonSkillData(Guid Id, Guid SkillId, string SkillName, string? SkillDefinition, string? Note);

public sealed record TeamDirectoryCriteria(Guid? LanguageId, bool InterpretersOnly, Guid? SkillId, string? Name, Guid? TrainingTypeId = null);

/// <summary>One team member's directory details (TEAM-1); <c>Trainings</c> names their current trainings only (TEAM-14).</summary>
public sealed record TeamMemberData(
    Guid PersonId, string Name, string? Positions, string? Languages, string? Skills, string? Contacts, string? Trainings = null,
    bool DoNotDisclose = false);
