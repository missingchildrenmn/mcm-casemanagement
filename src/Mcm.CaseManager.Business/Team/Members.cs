using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

/// <summary>
/// A team member's incidents and reprimands (TEAM-26). Directors only, never their own; members
/// never see theirs (TEAM-27); checked again in SQL. Every view is access-logged. Corrections are
/// edits; nothing is deleted.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class IncidentRecordsEdit : BusinessBase<IncidentRecordsEdit>
{
    public partial Guid PersonId { get; private set; }

    public partial PersonIncidentList Incidents { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(IncidentRecordsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));
        BusinessRules.AddRule(typeof(IncidentRecordsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] IMemberDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonIncidentList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.GetIncidentsAsync(personId);
        if (rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "incidents: not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("These records don't exist, or you can't see them.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(IncidentsProperty, await listPortal.FetchChildAsync(rows));
        // Only the person's id: a Director who is on the team must not learn from the audit
        // search how many incidents they have (TEAM-27).
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId],
            Detail: "incidents and reprimands"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IMemberDal dal, [Inject] IDalSessionFactory sessions)
    {
        var personId = ReadProperty(PersonIdProperty);
        await using var session = await sessions.BeginAsync();
        await dal.EnsureCanEditAsync(personId);
        await FieldManager.UpdateChildrenAsync(personId);
        await session.CommitAsync();
    }
}

/// <summary>One incident or reprimand (TEAM-26): facts only, no labels (as PER-10).</summary>
[CslaImplementProperties]
public partial class PersonIncidentEdit : BusinessBase<PersonIncidentEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Type")]
    public partial Guid IncidentTypeId { get; set; }

    public partial string TypeName { get; private set; }

    [Display(Name = "Date")]
    public partial DateTime? OccurredOn { get; set; }

    [Display(Name = "What happened")]
    [StringLength(8000)]
    public partial string Description { get; set; }

    [Display(Name = "Reported by")]
    [StringLength(200)]
    public partial string? ReportedBy { get; set; }

    [Display(Name = "Action taken")]
    [StringLength(4000)]
    public partial string? ActionTaken { get; set; }

    [Display(Name = "Follow-up and resolution")]
    [StringLength(4000)]
    public partial string? FollowUp { get; set; }

    [Display(Name = "Status")]
    public partial string Status { get; set; }

    [Display(Name = "Resolved")]
    public partial DateTime? ResolvedOn { get; set; }

    [Display(Name = "Member told")]
    public partial DateTime? InformedOn { get; set; }

    [Display(Name = "Member acknowledged")]
    public partial DateTime? AcknowledgedOn { get; set; }

    /// <summary>A case it concerns, by number; for reference only: it shows the entry to nobody else (TEAM-26).</summary>
    [Display(Name = "Case it concerns (number, optional)")]
    [StringLength(40)]
    public partial string? CaseNumber { get; set; }

    public partial int FileCount { get; private set; }

    public partial long Version { get; private set; }

    public static readonly IReadOnlyList<(string Value, string Display)> Statuses =
        [(IncidentStatus.Open, "Open"), (IncidentStatus.Resolved, "Resolved")];

    public void SetType(Guid id, string name)
    {
        IncidentTypeId = id;
        LoadProperty(TypeNameProperty, name);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(IncidentTypeIdProperty, "Choose a type."));
        BusinessRules.AddRule(new Required(OccurredOnProperty) { MessageText = "Enter the date." });
        BusinessRules.AddRule(new NotInFutureRule(OccurredOnProperty, "It can't be in the future."));
        BusinessRules.AddRule(new Required(DescriptionProperty) { MessageText = "Describe what happened, in facts." });
        BusinessRules.AddRule(new OneOfRule(StatusProperty, Statuses, allowEmpty: false, "Choose open or resolved."));
        BusinessRules.AddRule(new ResolvedRule(ResolvedOnProperty, StatusProperty, OccurredOnProperty));
        BusinessRules.AddRule(new Dependency(StatusProperty, ResolvedOnProperty));
        BusinessRules.AddRule(new Dependency(OccurredOnProperty, ResolvedOnProperty));
        BusinessRules.AddRule(new NotInFutureRule(ResolvedOnProperty, "It can't be resolved in the future."));
        BusinessRules.AddRule(new NotInFutureRule(InformedOnProperty, "That date is in the future."));
        BusinessRules.AddRule(new NotInFutureRule(AcknowledgedOnProperty, "That date is in the future."));
        BusinessRules.AddRule(new NotBeforeRule(InformedOnProperty, OccurredOnProperty, "The member can't be told before it happened."));
        BusinessRules.AddRule(new NotBeforeRule(AcknowledgedOnProperty, OccurredOnProperty, "The member can't acknowledge it before it happened."));
        BusinessRules.AddRule(new NotBeforeRule(AcknowledgedOnProperty, InformedOnProperty, "The member can't acknowledge it before being told."));
        BusinessRules.AddRule(new Dependency(OccurredOnProperty, InformedOnProperty));
        BusinessRules.AddRule(new Dependency(OccurredOnProperty, AcknowledgedOnProperty));
        BusinessRules.AddRule(new Dependency(InformedOnProperty, AcknowledgedOnProperty));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(TypeNameProperty, string.Empty);
        LoadProperty(DescriptionProperty, string.Empty);
        LoadProperty(StatusProperty, IncidentStatus.Open);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonIncidentData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(IncidentTypeIdProperty, data.IncidentTypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(OccurredOnProperty, data.OccurredOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(ReportedByProperty, data.ReportedBy);
        LoadProperty(ActionTakenProperty, data.ActionTaken);
        LoadProperty(FollowUpProperty, data.FollowUp);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(ResolvedOnProperty, PersonScreeningEdit.Day(data.ResolvedOn));
        LoadProperty(InformedOnProperty, PersonScreeningEdit.Day(data.InformedOn));
        LoadProperty(AcknowledgedOnProperty, PersonScreeningEdit.Day(data.AcknowledgedOn));
        LoadProperty(CaseNumberProperty, data.CaseNumber);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(VersionProperty, data.Version);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IMemberDal dal)
        => LoadProperty(IdProperty, await dal.InsertIncidentAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IMemberDal dal)
        => await dal.UpdateIncidentAsync(personId, ToData());

    /// <summary>Nothing is deleted except under a retention policy (TEAM-27).</summary>
    [DeleteSelfChild]
    private Task DeleteSelfChild(Guid personId)
        => throw new ChangeRefusedException("An incident or reprimand is never deleted. Correct it instead.");

    private PersonIncidentData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(IncidentTypeIdProperty), ReadProperty(TypeNameProperty),
        DateOnly.FromDateTime(ReadProperty(OccurredOnProperty) ?? throw new InvalidOperationException("A date is required.")),
        ReadProperty(DescriptionProperty).Trim(), PersonScreeningEdit.Clean(ReadProperty(ReportedByProperty)),
        PersonScreeningEdit.Clean(ReadProperty(ActionTakenProperty)), PersonScreeningEdit.Clean(ReadProperty(FollowUpProperty)),
        ReadProperty(StatusProperty), PersonScreeningEdit.Day(ReadProperty(ResolvedOnProperty)),
        PersonScreeningEdit.Day(ReadProperty(InformedOnProperty)), PersonScreeningEdit.Day(ReadProperty(AcknowledgedOnProperty)),
        PersonScreeningEdit.Clean(ReadProperty(CaseNumberProperty)), ReadProperty(FileCountProperty), ReadProperty(VersionProperty));

    /// <summary>A date, when given, is not before another one.</summary>
    private sealed class NotBeforeRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _other;
        private readonly string _message;

        public NotBeforeRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo other, string message)
            : base(primary)
        {
            _other = other;
            _message = message;
            InputProperties.Add(primary);
            InputProperties.Add(other);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime value && context.InputPropertyValues[_other] is DateTime other
                && value.Date < other.Date)
                context.AddErrorResult(_message);
        }
    }

    /// <summary>A resolved entry has its resolution date, not before it happened; an open one has none.</summary>
    private sealed class ResolvedRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _status;
        private readonly Csla.Core.IPropertyInfo _occurred;

        public ResolvedRule(Csla.Core.IPropertyInfo resolved, Csla.Core.IPropertyInfo status, Csla.Core.IPropertyInfo occurred)
            : base(resolved)
        {
            _status = status;
            _occurred = occurred;
            InputProperties.Add(resolved);
            InputProperties.Add(status);
            InputProperties.Add(occurred);
        }

        protected override void Execute(IRuleContext context)
        {
            var resolved = context.InputPropertyValues[PrimaryProperty!] as DateTime?;
            var isResolved = context.InputPropertyValues[_status] as string == IncidentStatus.Resolved;
            if (isResolved && resolved is null)
                context.AddErrorResult("Enter the date it was resolved.");
            else if (!isResolved && resolved is not null)
                context.AddErrorResult("An open entry has no resolution date: clear it, or mark it resolved.");
            else if (resolved is { } r && context.InputPropertyValues[_occurred] is DateTime occurred && r.Date < occurred.Date)
                context.AddErrorResult("It can't be resolved before it happened.");
        }
    }
}

public partial class PersonIncidentList : BusinessListBase<PersonIncidentList, PersonIncidentEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonIncidentData> rows, [Inject] IChildDataPortal<PersonIncidentEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>
/// A team member's other milestones (TEAM-29): Directors record them, never their own; Directors
/// and the person see them (TEAM-30). Checked in SQL; access-logged.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MilestoneRecordsEdit : BusinessBase<MilestoneRecordsEdit>
{
    public partial Guid PersonId { get; private set; }

    public partial PersonMilestoneList Milestones { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        // Anyone may ask (a member reads their own, whatever their role); SQL decides.
        BusinessRules.AddRule(typeof(MilestoneRecordsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));
        BusinessRules.AddRule(typeof(MilestoneRecordsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] IMemberDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonMilestoneList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.GetMilestonesAsync(personId);
        if (rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "milestones: not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("These milestones don't exist, or you can't see them.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(MilestonesProperty, await listPortal.FetchChildAsync(rows));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId], Detail: "milestones"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IMemberDal dal, [Inject] IDalSessionFactory sessions)
    {
        var personId = ReadProperty(PersonIdProperty);
        await using var session = await sessions.BeginAsync();
        await dal.EnsureCanEditAsync(personId);
        await FieldManager.UpdateChildrenAsync(personId);
        await session.CommitAsync();
    }
}

/// <summary>One milestone (TEAM-29).</summary>
[CslaImplementProperties]
public partial class PersonMilestoneEdit : BusinessBase<PersonMilestoneEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Milestone")]
    public partial Guid MilestoneTypeId { get; set; }

    public partial string TypeName { get; private set; }

    [Display(Name = "Date")]
    public partial DateTime? OccurredOn { get; set; }

    [Display(Name = "Note")]
    [StringLength(1000)]
    public partial string? Note { get; set; }

    public partial string? RecordedByName { get; private set; }

    public partial long Version { get; private set; }

    public void SetType(Guid id, string name)
    {
        MilestoneTypeId = id;
        LoadProperty(TypeNameProperty, name);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(MilestoneTypeIdProperty, "Choose a milestone, or remove this row."));
        BusinessRules.AddRule(new Required(OccurredOnProperty) { MessageText = "Enter the date." });
        BusinessRules.AddRule(new NotInFutureRule(OccurredOnProperty, "It can't be in the future."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(TypeNameProperty, string.Empty);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonMilestoneData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(MilestoneTypeIdProperty, data.MilestoneTypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(OccurredOnProperty, data.OccurredOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(NoteProperty, data.Note);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
        LoadProperty(VersionProperty, data.Version);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IMemberDal dal)
        => LoadProperty(IdProperty, await dal.InsertMilestoneAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IMemberDal dal)
        => await dal.UpdateMilestoneAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IMemberDal dal)
        => await dal.DeleteMilestoneAsync(personId, ReadProperty(IdProperty), ReadProperty(VersionProperty));

    private PersonMilestoneData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(MilestoneTypeIdProperty), ReadProperty(TypeNameProperty),
        DateOnly.FromDateTime(ReadProperty(OccurredOnProperty) ?? throw new InvalidOperationException("A date is required.")),
        PersonScreeningEdit.Clean(ReadProperty(NoteProperty)), null, ReadProperty(VersionProperty));
}

public partial class PersonMilestoneList : BusinessListBase<PersonMilestoneList, PersonMilestoneEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonMilestoneData> rows, [Inject] IChildDataPortal<PersonMilestoneEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>One entry of a member's timeline.</summary>
[CslaImplementProperties]
public partial class TimelineEntryInfo : ReadOnlyBase<TimelineEntryInfo>
{
    public partial DateTime On { get; private set; }
    public partial string Kind { get; private set; }
    public partial string What { get; private set; }
    public partial string? Detail { get; private set; }

    [FetchChild]
    private void FetchChild(TimelineEntryData data)
    {
        LoadProperty(OnProperty, data.On.ToDateTime(TimeOnly.MinValue));
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(WhatProperty, data.What);
        LoadProperty(DetailProperty, data.Detail);
    }
}

/// <summary>
/// A member's timeline (TEAM-28), built from what is already recorded: in full for Directors
/// (not their own), and positions, trainings, certifications and milestones only for the member
/// themselves (TEAM-30). Access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class MemberTimeline : ReadOnlyListBase<MemberTimeline, TimelineEntryInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(MemberTimeline), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    /// <param name="personId">The person, or <see cref="Guid.Empty"/> for the signed-in user's own record.</param>
    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] IMemberDal dal,
        [Inject] ITrainingDal trainings,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<TimelineEntryInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        if (personId == Guid.Empty)
            personId = await trainings.GetOwnPersonIdAsync()
                ?? throw new RecordNotFoundException("Your sign-in isn't linked to a person record yet. Ask the Administrator.");
        var data = await dal.GetTimelineAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "timeline: not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This timeline doesn't exist, or you can't see it.");
        }
        using (LoadListMode)
        {
            foreach (var row in data.Entries)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId],
            Detail: data.Full ? "timeline" : "own timeline"));
        if (data.Entries.Any(e => e.Kind == TimelineKinds.Hours))
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "time_entry", RecordIds: [personId], Detail: "timeline"));
        await session.CommitAsync();
    }
}

/// <summary>Display text for the timeline.</summary>
public static class TimelineText
{
    public static string Kind(string kind) => kind switch
    {
        TimelineKinds.Position => "Position",
        TimelineKinds.Training => "Training",
        TimelineKinds.Screening => "Screening",
        TimelineKinds.Reference => "Reference",
        TimelineKinds.Case => "Case",
        TimelineKinds.Incident => "Incident",
        TimelineKinds.Milestone => "Milestone",
        TimelineKinds.Hours => "Hours",
        _ => kind,
    };

    public static string KindClass(string kind) => kind switch
    {
        TimelineKinds.Incident => "text-bg-danger",
        TimelineKinds.Milestone => "text-bg-success",
        TimelineKinds.Hours => "text-bg-info",
        TimelineKinds.Case => "text-bg-primary",
        TimelineKinds.Screening or TimelineKinds.Reference => "text-bg-warning",
        _ => "text-bg-secondary",
    };
}
