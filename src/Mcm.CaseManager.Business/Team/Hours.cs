using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

// Volunteer hours (VOL-1 to VOL-5). People see and change their own entries; Directors see and
// correct everyone's and enter hours for team members who don't use the system. Checked in SQL.

public static class HoursText
{
    /// <summary>"1 hour", "2.5 hours".</summary>
    public static string Format(decimal hours)
        => hours == 1m ? "1 hour" : $"{hours.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)} hours";

    /// <summary>"0.25"-style figure for a table cell.</summary>
    public static string Figure(decimal hours) => hours.ToString("#,0.##", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>"Dec 8, 2026" or "Dec 8 – Dec 14, 2026" for a period.</summary>
    public static string When(DateTime on, DateTime? end)
        => end is { } e ? $"{on.ToString("d")} – {e.ToString("d")}" : on.ToString("d");
}

/// <summary>What "Log time" on "my work" needs (VOL-2): the user's person record, last type and hours this year.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TimeLogContext : ReadOnlyBase<TimeLogContext>
{
    /// <summary>The account has a person record, so it can log time.</summary>
    public partial bool CanLog { get; private set; }

    public partial Guid PersonId { get; private set; }
    public partial decimal YearHours { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TimeLogContext), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    [Fetch]
    private async Task Fetch([Inject] ITimeDal dal)
    {
        var data = await dal.GetLogContextAsync();
        LoadProperty(CanLogProperty, data is not null);
        LoadProperty(PersonIdProperty, data?.PersonId ?? Guid.Empty);
        LoadProperty(YearHoursProperty, data?.YearHours ?? 0m);
    }
}

/// <summary>One time entry, as a list shows it.</summary>
[CslaImplementProperties]
public partial class TimeEntryInfo : ReadOnlyBase<TimeEntryInfo>
{
    public partial Guid Id { get; private set; }
    public partial DateTime WorkedOn { get; private set; }
    public partial DateTime? PeriodEnd { get; private set; }
    public partial decimal Hours { get; private set; }
    public partial string TimeTypeName { get; private set; }
    public partial Guid? CaseId { get; private set; }
    public partial string? CaseNumber { get; private set; }
    public partial bool FromActivity { get; private set; }
    public partial string? Note { get; private set; }
    public partial string? EnteredBy { get; private set; }

    [FetchChild]
    private void FetchChild(TimeEntryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(WorkedOnProperty, data.WorkedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(PeriodEndProperty, data.PeriodEnd?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(HoursProperty, data.Hours);
        LoadProperty(TimeTypeNameProperty, data.TimeTypeName);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(CaseNumberProperty, data.CaseNumber);
        LoadProperty(FromActivityProperty, data.ActivityId is not null);
        LoadProperty(NoteProperty, data.Note);
        LoadProperty(EnteredByProperty, data.EnteredByName);
    }
}

public partial class TimeEntryInfoList : ReadOnlyListBase<TimeEntryInfoList, TimeEntryInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<TimeEntryData> rows, [Inject] IChildDataPortal<TimeEntryInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A person's hours in a period (VOL-5): their own, or anyone's for a Director.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TimeSheet : ReadOnlyBase<TimeSheet>
{
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial bool CanEnter { get; private set; }
    public partial decimal TotalHours { get; private set; }
    public partial TimeEntryInfoList Entries { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TimeSheet), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    [Fetch]
    private async Task Fetch(Guid personId, DateTime from, DateTime to, [Inject] ITimeDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<TimeEntryInfoList> entriesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListAsync(personId, DateOnly.FromDateTime(from), DateOnly.FromDateTime(to));
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "hours"));
            await session.CommitAsync();
            throw new RecordNotFoundException("You can't see this person's hours.");
        }
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(CanEnterProperty, data.CanEnter);
        LoadProperty(TotalHoursProperty, data.Entries.Sum(e => e.Hours));
        LoadProperty(EntriesProperty, await entriesPortal.FetchChildAsync(data.Entries));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "time_entry", RecordIds: [data.PersonId], Detail: "hours"));
        await session.CommitAsync();
    }
}

/// <summary>The people a Director may enter hours for: everyone who is or was on the team (VOL-5).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TimePeopleList : ReadOnlyListBase<TimePeopleList, LookupInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TimePeopleList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch([Inject] ITimeDal dal, [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = await dal.ListTeamAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// VOL-4: after an activity with a duration is saved, its hours offered to the person who recorded
/// it, so nothing is entered twice. <see cref="Hours"/> is null when there is nothing to offer.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ActivityTimeOffer : ReadOnlyBase<ActivityTimeOffer>
{
    public partial decimal? Hours { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ActivityTimeOffer), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid activityId, [Inject] ITimeDal dal)
        => LoadProperty(HoursProperty, (await dal.GetActivityOfferAsync(activityId))?.Hours);
}

/// <summary>
/// One time entry (VOL-1, VOL-3): a day or a period, hours, the kind of time, and optionally a
/// note and one of the person's own cases. From an activity (VOL-4) it starts with the activity's
/// date, duration and case.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TimeEntryEdit : BusinessBase<TimeEntryEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }

    [Display(Name = "Date")]
    public partial DateTime? WorkedOn { get; set; }

    [Display(Name = "Over a period (for example a week)")]
    public partial bool IsPeriod { get; set; }

    [Display(Name = "Period ends")]
    public partial DateTime? PeriodEnd { get; set; }

    [Display(Name = "Hours")]
    public partial decimal? Hours { get; set; }

    /// <summary>As a Guid string.</summary>
    [Display(Name = "Kind of time")]
    public partial string? TimeTypeId { get; set; }

    /// <summary>As a Guid string, or empty for none.</summary>
    [Display(Name = "Case (optional)")]
    public partial string? CaseId { get; set; }

    [Display(Name = "Note (optional)")]
    [StringLength(TimeLimits.Note)]
    public partial string? Note { get; set; }

    public partial Guid? ActivityId { get; private set; }
    public partial string? EnteredBy { get; private set; }
    public partial bool CanChange { get; private set; }
    public partial long Version { get; private set; }
    public partial ConnectionChoiceList Types { get; private set; }
    public partial ConnectionChoiceList Cases { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(WorkedOnProperty) { MessageText = "Enter the date." });
        BusinessRules.AddRule(new Required(HoursProperty) { MessageText = "Enter the hours." });
        BusinessRules.AddRule(new Required(TimeTypeIdProperty) { MessageText = "Choose the kind of time." });
        BusinessRules.AddRule(new HoursRule(HoursProperty, WorkedOnProperty, IsPeriodProperty, PeriodEndProperty));
        BusinessRules.AddRule(new PeriodEndRule(PeriodEndProperty, WorkedOnProperty, IsPeriodProperty));
        foreach (var p in new Csla.Core.IPropertyInfo[] { WorkedOnProperty, IsPeriodProperty, PeriodEndProperty })
            BusinessRules.AddRule(new Dependency(p, HoursProperty));
        BusinessRules.AddRule(new Dependency(WorkedOnProperty, PeriodEndProperty));
        BusinessRules.AddRule(new Dependency(IsPeriodProperty, PeriodEndProperty));
    }

    /// <summary>A period has an end, after the day it starts.</summary>
    private sealed class PeriodEndRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo workedOn;
        private readonly Csla.Core.IPropertyInfo isPeriod;

        public PeriodEndRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo workedOn, Csla.Core.IPropertyInfo isPeriod)
            : base(primary)
        {
            this.workedOn = workedOn;
            this.isPeriod = isPeriod;
            InputProperties.Add(primary);
            InputProperties.Add(workedOn);
            InputProperties.Add(isPeriod);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[isPeriod] is not true)
                return;
            if (context.InputPropertyValues[PrimaryProperty!] is not DateTime end)
                context.AddErrorResult("Enter when the period ends.");
            else if (context.InputPropertyValues[workedOn] is DateTime start && end.Date <= start.Date)
                context.AddErrorResult("A period ends after the day it starts.");
        }
    }

    /// <summary>More than 0, and no more than the day or period holds (when the period is valid).</summary>
    private sealed class HoursRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo workedOn;
        private readonly Csla.Core.IPropertyInfo isPeriod;
        private readonly Csla.Core.IPropertyInfo periodEnd;

        public HoursRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo workedOn, Csla.Core.IPropertyInfo isPeriod, Csla.Core.IPropertyInfo periodEnd)
            : base(primary)
        {
            this.workedOn = workedOn;
            this.isPeriod = isPeriod;
            this.periodEnd = periodEnd;
            InputProperties.Add(primary);
            InputProperties.Add(workedOn);
            InputProperties.Add(isPeriod);
            InputProperties.Add(periodEnd);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is not decimal hours)
                return;
            if (hours <= 0)
            {
                context.AddErrorResult("Enter a number of hours above 0, such as 1.5.");
                return;
            }
            if (hours > TimeLimits.MaxHours)
            {
                context.AddErrorResult($"At most {TimeLimits.MaxHours:0} hours in one entry.");
                return;
            }
            if (context.InputPropertyValues[workedOn] is not DateTime start)
                return;
            var days = 1;
            if (context.InputPropertyValues[isPeriod] is true)
            {
                // PeriodEndRule reports a missing or early end on its own field.
                if (context.InputPropertyValues[periodEnd] is not DateTime end || end.Date <= start.Date)
                    return;
                days = (end.Date - start.Date).Days + 1;
            }
            if (hours > 24m * days)
                context.AddErrorResult(days == 1 ? "A day has 24 hours: log a longer stretch as a period." : $"That period has {24 * days} hours at most.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        var all = McmRoles.All.ToArray();
        BusinessRules.AddRule(typeof(TimeEntryEdit), new IsInRole(AuthorizationActions.CreateObject, all));
        BusinessRules.AddRule(typeof(TimeEntryEdit), new IsInRole(AuthorizationActions.GetObject, all));
        BusinessRules.AddRule(typeof(TimeEntryEdit), new IsInRole(AuthorizationActions.EditObject, all));
        BusinessRules.AddRule(typeof(TimeEntryEdit), new IsInRole(AuthorizationActions.DeleteObject, all));
    }

    /// <param name="personId">Whose hours: the user's own, or a team member's for a Director.</param>
    /// <param name="activityId">VOL-4: the activity whose duration is logged, or <see cref="Guid.Empty"/>.</param>
    [Create]
    private async Task Create(Guid personId, Guid activityId, [Inject] ITimeDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        await using var session = await sessions.BeginAsync();
        if (!await dal.CanEnterAsync(personId))
            throw new RecordNotFoundException("You can't enter hours for this person.");
        var context = await dal.GetLogContextAsync();
        var own = context?.PersonId == personId;
        ActivityTimeOfferData? offer = null;
        if (activityId != Guid.Empty)
        {
            offer = own ? await dal.GetActivityOfferAsync(activityId) : null;
            if (offer is null)
                throw new ChangeRefusedException("There are no hours to log from this activity.");
        }
        LoadProperty(PersonIdProperty, personId);
        // Whose hours, for a Director entering someone else's (the check above already passed).
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        LoadProperty(PersonNameProperty, (await dal.ListAsync(personId, today, today))?.PersonName ?? string.Empty);
        LoadProperty(WorkedOnProperty, (offer?.On ?? today).ToDateTime(TimeOnly.MinValue));
        LoadProperty(IsPeriodProperty, false);
        LoadProperty(PeriodEndProperty, null);
        LoadProperty(HoursProperty, offer?.Hours);
        // VOL-2: the kind of time the user last logged.
        LoadProperty(TimeTypeIdProperty, own ? context!.LastTypeId?.ToString() : null);
        LoadProperty(CaseIdProperty, offer?.CaseId?.ToString() ?? string.Empty);
        LoadProperty(NoteProperty, null);
        LoadProperty(ActivityIdProperty, offer is null ? null : activityId);
        LoadProperty(EnteredByProperty, null);
        LoadProperty(CanChangeProperty, true);
        LoadProperty(TypesProperty, await choicePortal.FetchChildAsync(await dal.ListTypesAsync(null)));
        LoadProperty(CasesProperty, await choicePortal.FetchChildAsync(await dal.ListCasesAsync(personId)));
        // A Director entering someone else's hours sees their name and cases.
        if (!own)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "time_entry", RecordIds: [personId], Detail: "new"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] ITimeDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "time_entry", RecordIds: [id]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That entry doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(WorkedOnProperty, data.WorkedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(IsPeriodProperty, data.PeriodEnd is not null);
        LoadProperty(PeriodEndProperty, data.PeriodEnd?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(HoursProperty, data.Hours);
        LoadProperty(TimeTypeIdProperty, data.TimeTypeId.ToString());
        LoadProperty(CaseIdProperty, data.CaseId?.ToString() ?? string.Empty);
        LoadProperty(NoteProperty, data.Note);
        LoadProperty(ActivityIdProperty, data.ActivityId);
        LoadProperty(EnteredByProperty, data.EnteredByName);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(TypesProperty, await choicePortal.FetchChildAsync(await dal.ListTypesAsync(data.TimeTypeId)));
        LoadProperty(CasesProperty, await choicePortal.FetchChildAsync(await dal.ListCasesAsync(data.PersonId)));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "time_entry", RecordIds: [data.Id, data.PersonId]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ITimeDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] ITimeDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    [DeleteSelf]
    private async Task DeleteSelf([Inject] ITimeDal dal)
        => await dal.DeleteAsync(ReadProperty(IdProperty), ReadProperty(VersionProperty));

    private TimeEntryUpdate ToUpdate()
    {
        var start = DateOnly.FromDateTime(ReadProperty(WorkedOnProperty) ?? DateTime.Today);
        return new TimeEntryUpdate(
            ReadProperty(IdProperty), ReadProperty(PersonIdProperty), start,
            ReadProperty(IsPeriodProperty) && ReadProperty(PeriodEndProperty) is { } end ? DateOnly.FromDateTime(end) : null,
            ReadProperty(HoursProperty) ?? 0m,
            Guid.TryParse(ReadProperty(TimeTypeIdProperty), out var type) ? type : Guid.Empty,
            Guid.TryParse(ReadProperty(CaseIdProperty), out var caseId) ? caseId : null,
            ReadProperty(ActivityIdProperty), ReadProperty(NoteProperty), ReadProperty(VersionProperty));
    }
}
