using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

/// <summary>
/// A person's affiliations with MCM (PER-12) and skills (TEAM-4). Anyone who can see the person
/// reads them; only Directors change them, never their own (TEAM-3, TEAM-11), checked again in
/// SQL. Adding a team affiliation protects the person's client history from then on (TEAM-12).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TeamDetailsEdit : BusinessBase<TeamDetailsEdit>
{
    public partial Guid PersonId { get; private set; }

    /// <summary>Whether the person has ever had a team affiliation, as last saved.</summary>
    public partial bool IsTeamMember { get; private set; }

    public partial AffiliationList Affiliations { get; private set; }

    public partial PersonSkillList Skills { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new SkillsOnceRule(SkillsProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TeamDetailsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(TeamDetailsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    protected override void OnChildChanged(Csla.Core.ChildChangedEventArgs e)
    {
        // Checked before the event goes out, because the page works out then whether it can be saved.
        if (e.ChildObject is PersonSkillEdit or PersonSkillList)
            BusinessRules.CheckRules(SkillsProperty);
        base.OnChildChanged(e);
    }

    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] ITeamDal dal,
        [Inject] IChildDataPortal<AffiliationList> affiliationsPortal,
        [Inject] IChildDataPortal<PersonSkillList> skillsPortal)
    {
        // Shown with the person, whose screen writes the access-log entry.
        var data = await dal.GetDetailsAsync(personId)
            ?? throw new RecordNotFoundException("This person doesn't exist, or you can't see them.");
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(IsTeamMemberProperty, data.IsTeamMember);
        LoadProperty(AffiliationsProperty, await affiliationsPortal.FetchChildAsync(data.Affiliations));
        LoadProperty(SkillsProperty, await skillsPortal.FetchChildAsync(data.Skills));
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ITeamDal dal, [Inject] IDalSessionFactory sessions)
    {
        var personId = ReadProperty(PersonIdProperty);
        await using var session = await sessions.BeginAsync();
        await dal.EnsureCanEditAsync(personId);
        await FieldManager.UpdateChildrenAsync(personId);
        var after = await dal.GetDetailsAsync(personId);
        LoadProperty(IsTeamMemberProperty, after?.IsTeamMember ?? false);
        await session.CommitAsync();
    }

    /// <summary>Each skill listed once.</summary>
    private sealed class SkillsOnceRule : BusinessRule
    {
        public SkillsOnceRule(Csla.Core.IPropertyInfo primary)
            : base(primary)
        {
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is PersonSkillList list
                && list.Where(s => s.SkillId != Guid.Empty).GroupBy(s => s.SkillId).Any(g => g.Count() > 1))
                context.AddErrorResult("Each skill can be listed only once.");
        }
    }
}

/// <summary>One affiliation: a position held, with optional from/to dates (PER-12).</summary>
[CslaImplementProperties]
public partial class AffiliationEdit : BusinessBase<AffiliationEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Position")]
    public partial Guid AffiliationTypeId { get; set; }

    public partial string TypeName { get; private set; }

    [Display(Name = "From")]
    public partial DateTime? StartedOn { get; set; }

    [Display(Name = "To")]
    public partial DateTime? EndedOn { get; set; }

    [Display(Name = "Notes")]
    [StringLength(500)]
    public partial string? Notes { get; set; }

    /// <summary>Current: started (or no start date) and not yet ended, in Minnesota.</summary>
    public bool IsCurrent(DateOnly today)
        => (StartedOn is not { } s || DateOnly.FromDateTime(s) <= today) && (EndedOn is not { } e || DateOnly.FromDateTime(e) >= today);

    public void SetType(Guid id, string name)
    {
        AffiliationTypeId = id;
        LoadProperty(TypeNameProperty, name);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new People.ChosenRule(AffiliationTypeIdProperty, "Choose a position, or remove this row."));
        BusinessRules.AddRule(new EndAfterStartRule(EndedOnProperty, StartedOnProperty));
        BusinessRules.AddRule(new Dependency(StartedOnProperty, EndedOnProperty));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(TypeNameProperty, string.Empty);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(AffiliationData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(AffiliationTypeIdProperty, data.AffiliationTypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(StartedOnProperty, data.StartedOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(EndedOnProperty, data.EndedOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(NotesProperty, data.Notes);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] ITeamDal dal)
        => LoadProperty(IdProperty, await dal.InsertAffiliationAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] ITeamDal dal)
        => await dal.UpdateAffiliationAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] ITeamDal dal)
        => await dal.DeleteAffiliationAsync(personId, ReadProperty(IdProperty));

    private AffiliationData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(AffiliationTypeIdProperty), ReadProperty(TypeNameProperty), false,
        ReadProperty(StartedOnProperty) is { } s ? DateOnly.FromDateTime(s) : null,
        ReadProperty(EndedOnProperty) is { } e ? DateOnly.FromDateTime(e) : null,
        string.IsNullOrWhiteSpace(ReadProperty(NotesProperty)) ? null : ReadProperty(NotesProperty)!.Trim());

    private sealed class EndAfterStartRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _start;

        public EndAfterStartRule(Csla.Core.IPropertyInfo end, Csla.Core.IPropertyInfo start)
            : base(end)
        {
            _start = start;
            InputProperties.Add(end);
            InputProperties.Add(start);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime end
                && context.InputPropertyValues[_start] is DateTime start
                && end.Date < start.Date)
                context.AddErrorResult("The end date can't be before the start date.");
        }
    }
}

public partial class AffiliationList : BusinessListBase<AffiliationList, AffiliationEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<AffiliationData> rows, [Inject] IChildDataPortal<AffiliationEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>One skill a person has, with an optional note (TEAM-4).</summary>
[CslaImplementProperties]
public partial class PersonSkillEdit : BusinessBase<PersonSkillEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Skill")]
    public partial Guid SkillId { get; set; }

    public partial string SkillName { get; private set; }

    public partial string? SkillDefinition { get; private set; }

    [Display(Name = "Note")]
    [StringLength(500)]
    public partial string? Note { get; set; }

    /// <summary>Chooses the skill of a new row; a saved row keeps its skill (remove it and add another).</summary>
    public void SetSkill(Guid id, string name, string? definition)
    {
        if (!IsNew)
            throw new InvalidOperationException("A saved skill row keeps its skill; remove it and add another.");
        SkillId = id;
        LoadProperty(SkillNameProperty, name);
        LoadProperty(SkillDefinitionProperty, definition);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new People.ChosenRule(SkillIdProperty, "Choose a skill, or remove this row."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(SkillNameProperty, string.Empty);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonSkillData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(SkillIdProperty, data.SkillId);
        LoadProperty(SkillNameProperty, data.SkillName);
        LoadProperty(SkillDefinitionProperty, data.SkillDefinition);
        LoadProperty(NoteProperty, data.Note);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] ITeamDal dal)
        => LoadProperty(IdProperty, await dal.InsertSkillAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] ITeamDal dal)
        => await dal.UpdateSkillAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] ITeamDal dal)
        => await dal.DeleteSkillAsync(personId, ReadProperty(IdProperty));

    private PersonSkillData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(SkillIdProperty), ReadProperty(SkillNameProperty), ReadProperty(SkillDefinitionProperty),
        string.IsNullOrWhiteSpace(ReadProperty(NoteProperty)) ? null : ReadProperty(NoteProperty)!.Trim());
}

public partial class PersonSkillList : BusinessListBase<PersonSkillList, PersonSkillEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonSkillData> rows, [Inject] IChildDataPortal<PersonSkillEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}
