using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

/// <summary>One team member's directory details (TEAM-1): never anything about them as a client.</summary>
[CslaImplementProperties]
public partial class TeamMemberInfo : ReadOnlyBase<TeamMemberInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Positions { get; private set; }
    public partial string? Languages { get; private set; }
    public partial string? Skills { get; private set; }
    public partial string? Contacts { get; private set; }
    public partial string? Trainings { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared outside MCM.</summary>
    public partial bool DoNotDisclose { get; private set; }

    [FetchChild]
    private void FetchChild(TeamMemberData data)
    {
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(PositionsProperty, data.Positions);
        LoadProperty(LanguagesProperty, data.Languages);
        LoadProperty(SkillsProperty, data.Skills);
        LoadProperty(ContactsProperty, data.Contacts);
        LoadProperty(TrainingsProperty, data.Trainings);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
    }
}

/// <summary>
/// The team directory: people with a current team position, found by language (and whether
/// they interpret), skill and name (TEAM-1, TEAM-2, TEAM-5). Every user may search it (TEAM-3).
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TeamDirectory : ReadOnlyListBase<TeamDirectory, TeamMemberInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TeamDirectory), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));
    }

    /// <param name="languageId">A language, or <see cref="Guid.Empty"/> for any.</param>
    /// <param name="interpretersOnly">Only people who can interpret in that language.</param>
    /// <param name="skillId">A skill, or <see cref="Guid.Empty"/> for any.</param>
    /// <param name="name">Part of a name, or empty.</param>
    /// <param name="trainingTypeId">A current training or certification, or <see cref="Guid.Empty"/> for any (TEAM-16).</param>
    [Fetch]
    private async Task Fetch(
        Guid languageId,
        bool interpretersOnly,
        Guid skillId,
        string name,
        Guid trainingTypeId,
        [Inject] ITeamDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<TeamMemberInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListDirectoryAsync(new TeamDirectoryCriteria(
            languageId == Guid.Empty ? null : languageId, interpretersOnly,
            skillId == Guid.Empty ? null : skillId, string.IsNullOrWhiteSpace(name) ? null : name,
            trainingTypeId == Guid.Empty ? null : trainingTypeId));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // Record IDs and filter IDs only: the name typed is not logged.
        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "person", RecordIds: [.. rows.Select(r => r.PersonId)],
            Detail: $"team directory: language {languageId}, interpreters {interpretersOnly}, skill {skillId}, training {trainingTypeId}, name {(string.IsNullOrWhiteSpace(name) ? "none" : "given")}"));
        await session.CommitAsync();
    }
}

/// <summary>Which choice list a team screen needs.</summary>
public enum TeamChoiceKind
{
    Positions,
    Skills,
    Languages,
    IncidentTypes,
    MilestoneTypes,
}

/// <summary>
/// The positions, skills and languages team screens choose from. Reference lists, so reading
/// them is not access-logged; every user may read them, for the directory filters.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TeamChoiceList : ReadOnlyListBase<TeamChoiceList, LookupInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TeamChoiceList), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));
    }

    public LookupInfo? Find(Guid id) => this.FirstOrDefault(x => x.Id == id);

    [Fetch]
    private async Task Fetch(
        TeamChoiceKind kind,
        [Inject] ITeamDal team,
        [Inject] IPersonDal people,
        [Inject] IMemberDal members,
        [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = kind switch
        {
            TeamChoiceKind.Positions => await team.ListAffiliationTypesAsync(),
            TeamChoiceKind.Skills => await team.ListSkillsAsync(),
            TeamChoiceKind.Languages => [.. (await people.ListLanguagesAsync()).Select(l => new LookupData(l.Id, l.Name, null))],
            TeamChoiceKind.IncidentTypes => await members.ListIncidentTypesAsync(),
            TeamChoiceKind.MilestoneTypes => await members.ListMilestoneTypesAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
