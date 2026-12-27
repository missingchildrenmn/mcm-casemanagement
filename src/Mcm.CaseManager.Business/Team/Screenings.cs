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
/// A team member's screenings (TEAM-17) and reference letters (TEAM-22). Directors only, never
/// their own (TEAM-18, TEAM-11); checked again in SQL. Access-logged.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ScreeningRecordsEdit : BusinessBase<ScreeningRecordsEdit>
{
    public partial Guid PersonId { get; private set; }

    public partial PersonScreeningList Screenings { get; private set; }

    public partial PersonReferenceList References { get; private set; }

    /// <summary>How many references each team member is expected to have (TEAM-23).</summary>
    public partial int ExpectedReferences { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ScreeningRecordsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));
        BusinessRules.AddRule(typeof(ScreeningRecordsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] IScreeningDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonScreeningList> screeningsPortal,
        [Inject] IChildDataPortal<PersonReferenceList> referencesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetForPersonAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "screenings: not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("These screenings don't exist, or you can't see them.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(ScreeningsProperty, await screeningsPortal.FetchChildAsync(data.Screenings));
        LoadProperty(ReferencesProperty, await referencesPortal.FetchChildAsync(data.References));
        LoadProperty(ExpectedReferencesProperty, data.ExpectedReferences);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId],
            Detail: "screenings and references"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IScreeningDal dal, [Inject] IDalSessionFactory sessions)
    {
        var personId = ReadProperty(PersonIdProperty);
        await using var session = await sessions.BeginAsync();
        await dal.EnsureCanEditAsync(personId);
        await FieldManager.UpdateChildrenAsync(personId);
        await session.CommitAsync();
    }
}

/// <summary>One screening (TEAM-17); its expiry follows the type's validity unless a Director gives a reason (TEAM-19).</summary>
[CslaImplementProperties]
public partial class PersonScreeningEdit : BusinessBase<PersonScreeningEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Screening")]
    public partial Guid ScreeningTypeId { get; set; }

    public partial string TypeName { get; private set; }

    /// <summary>The type's standard validity in months, if MCM has set one (TEAM-19).</summary>
    public partial int? ValidityMonths { get; private set; }

    [Display(Name = "Run by")]
    [StringLength(200)]
    public partial string? Provider { get; set; }

    [Display(Name = "Requested")]
    public partial DateTime? RequestedOn { get; set; }

    [Display(Name = "Completed")]
    public partial DateTime? CompletedOn { get; set; }

    [Display(Name = "Status")]
    public partial string Status { get; set; }

    [Display(Name = "Expires")]
    public partial DateTime? ExpiresOn { get; set; }

    [Display(Name = "Why the expiry differs from the standard")]
    [StringLength(500)]
    public partial string? ExpiryReason { get; set; }

    [Display(Name = "Notes")]
    [StringLength(2000)]
    public partial string? Notes { get; set; }

    /// <summary>One of <see cref="ScreeningStanding"/>, as last loaded.</summary>
    public partial string Standing { get; private set; }

    public partial int FileCount { get; private set; }

    public partial long Version { get; private set; }

    /// <summary>The dates as loaded: an old screening entered before a validity was set isn't asked for a reason until its dates change.</summary>
    public partial DateTime? LoadedCompletedOn { get; private set; }

    public partial DateTime? LoadedExpiresOn { get; private set; }

    public partial int? LoadedValidityMonths { get; private set; }

    [NonSerialized]
    private DateTime? _autoExpiry;

    /// <summary>The expiry the type's validity gives, if both it and a completion date are known.</summary>
    public DateTime? StandardExpiry => CompletedOn is { } done && ValidityMonths is { } months ? done.Date.AddMonths(months) : null;

    public void SetType(Guid id, string name, int? validityMonths)
    {
        LoadProperty(TypeNameProperty, name);
        LoadProperty(ValidityMonthsProperty, validityMonths);
        ApplyStandardExpiry();
        BusinessRules.CheckRules(ExpiresOnProperty);
        // Last: it tells the page, which works out whether the screenings can be saved.
        ScreeningTypeId = id;
    }

    /// <summary>
    /// Fills in the expiry date from the type's validity when it is empty, or when it was filled
    /// in that way and not changed since (so correcting the completion date moves it too).
    /// </summary>
    public void ApplyStandardExpiry()
    {
        var filledByUs = ExpiresOn is null || (_autoExpiry is { } auto && ExpiresOn == auto);
        if (!filledByUs)
            return;
        if (StandardExpiry is not { } expiry)
        {
            if (_autoExpiry is not null)
            {
                ExpiresOn = null;
                _autoExpiry = null;
            }
            return;
        }
        ExpiresOn = expiry;
        _autoExpiry = expiry;
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(ScreeningTypeIdProperty, "Choose a screening, or remove this row."));
        BusinessRules.AddRule(new OneOfRule(StatusProperty, ScreeningText.Statuses, allowEmpty: false, "Choose a status."));
        BusinessRules.AddRule(new CompletedRule(CompletedOnProperty, StatusProperty, RequestedOnProperty));
        BusinessRules.AddRule(new Dependency(StatusProperty, CompletedOnProperty));
        BusinessRules.AddRule(new Dependency(RequestedOnProperty, CompletedOnProperty));
        BusinessRules.AddRule(new NotInFutureRule(CompletedOnProperty, "It can't be completed in the future."));
        BusinessRules.AddRule(new NotInFutureRule(RequestedOnProperty, "It can't be requested in the future."));
        BusinessRules.AddRule(new ExpiryRule(ExpiresOnProperty, CompletedOnProperty));
        BusinessRules.AddRule(new Dependency(CompletedOnProperty, ExpiresOnProperty));
        BusinessRules.AddRule(new ExpiryReasonRule(ExpiryReasonProperty, ExpiresOnProperty, CompletedOnProperty, ValidityMonthsProperty,
            LoadedExpiresOnProperty, LoadedCompletedOnProperty, LoadedValidityMonthsProperty));
        BusinessRules.AddRule(new Dependency(ExpiresOnProperty, ExpiryReasonProperty));
        BusinessRules.AddRule(new Dependency(CompletedOnProperty, ExpiryReasonProperty));
        BusinessRules.AddRule(new Dependency(ValidityMonthsProperty, ExpiryReasonProperty));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(TypeNameProperty, string.Empty);
        LoadProperty(StatusProperty, ScreeningStatus.Pending);
        LoadProperty(StandingProperty, ScreeningStanding.Pending);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonScreeningData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(ScreeningTypeIdProperty, data.ScreeningTypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(ValidityMonthsProperty, data.ValidityMonths);
        LoadProperty(ProviderProperty, data.Provider);
        LoadProperty(RequestedOnProperty, Day(data.RequestedOn));
        LoadProperty(CompletedOnProperty, Day(data.CompletedOn));
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(ExpiresOnProperty, Day(data.ExpiresOn));
        LoadProperty(ExpiryReasonProperty, data.ExpiryReason);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(StandingProperty, data.Standing);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(LoadedCompletedOnProperty, Day(data.CompletedOn));
        LoadProperty(LoadedExpiresOnProperty, Day(data.ExpiresOn));
        LoadProperty(LoadedValidityMonthsProperty, data.ValidityMonths);
        // A stored expiry that is the standard one keeps following the completion date.
        if (ExpiresOn is { } stored && stored == StandardExpiry)
            _autoExpiry = stored;
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IScreeningDal dal)
        => LoadProperty(IdProperty, await dal.InsertScreeningAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IScreeningDal dal)
        => await dal.UpdateScreeningAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IScreeningDal dal)
        => await dal.DeleteScreeningAsync(personId, ReadProperty(IdProperty), ReadProperty(VersionProperty));

    internal static DateTime? Day(DateOnly? date) => date?.ToDateTime(TimeOnly.MinValue);

    internal static DateOnly? Day(DateTime? date) => date is { } d ? DateOnly.FromDateTime(d) : null;

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private PersonScreeningData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(ScreeningTypeIdProperty), ReadProperty(TypeNameProperty), Clean(ReadProperty(ProviderProperty)),
        Day(ReadProperty(RequestedOnProperty)), Day(ReadProperty(CompletedOnProperty)), ReadProperty(StatusProperty),
        Day(ReadProperty(ExpiresOnProperty)), Clean(ReadProperty(ExpiryReasonProperty)), Clean(ReadProperty(NotesProperty)),
        ReadProperty(StandingProperty), ReadProperty(FileCountProperty), ReadProperty(VersionProperty));

    /// <summary>A cleared screening, or one needing review, has a completion date, not before it was requested.</summary>
    private sealed class CompletedRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _status;
        private readonly Csla.Core.IPropertyInfo _requested;

        public CompletedRule(Csla.Core.IPropertyInfo completed, Csla.Core.IPropertyInfo status, Csla.Core.IPropertyInfo requested)
            : base(completed)
        {
            _status = status;
            _requested = requested;
            InputProperties.Add(completed);
            InputProperties.Add(status);
            InputProperties.Add(requested);
        }

        protected override void Execute(IRuleContext context)
        {
            var completed = context.InputPropertyValues[PrimaryProperty!] as DateTime?;
            if (completed is null && context.InputPropertyValues[_status] is ScreeningStatus.Cleared or ScreeningStatus.NeedsReview)
                context.AddErrorResult("Enter the date it was completed.");
            else if (completed is { } done && context.InputPropertyValues[_requested] is DateTime requested && done.Date < requested.Date)
                context.AddErrorResult("It can't be completed before it was requested.");
        }
    }

    private sealed class ExpiryRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _completed;

        public ExpiryRule(Csla.Core.IPropertyInfo expires, Csla.Core.IPropertyInfo completed)
            : base(expires)
        {
            _completed = completed;
            InputProperties.Add(expires);
            InputProperties.Add(completed);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime expires
                && context.InputPropertyValues[_completed] is DateTime completed
                && expires.Date < completed.Date)
                context.AddErrorResult("It can't expire before it was completed.");
        }
    }

    /// <summary>
    /// TEAM-19: an expiry other than the one the type's validity gives (including any expiry on a
    /// type without one) needs a reason. A screening as loaded is left alone until its dates or its type change.
    /// </summary>
    private sealed class ExpiryReasonRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _expires;
        private readonly Csla.Core.IPropertyInfo _completed;
        private readonly Csla.Core.IPropertyInfo _validity;
        private readonly Csla.Core.IPropertyInfo _loadedExpires;
        private readonly Csla.Core.IPropertyInfo _loadedCompleted;
        private readonly Csla.Core.IPropertyInfo _loadedValidity;

        public ExpiryReasonRule(Csla.Core.IPropertyInfo reason, Csla.Core.IPropertyInfo expires, Csla.Core.IPropertyInfo completed,
            Csla.Core.IPropertyInfo validity, Csla.Core.IPropertyInfo loadedExpires, Csla.Core.IPropertyInfo loadedCompleted,
            Csla.Core.IPropertyInfo loadedValidity)
            : base(reason)
        {
            _loadedValidity = loadedValidity;
            InputProperties.Add(loadedValidity);
            _expires = expires;
            _completed = completed;
            _validity = validity;
            _loadedExpires = loadedExpires;
            _loadedCompleted = loadedCompleted;
            InputProperties.Add(reason);
            InputProperties.Add(expires);
            InputProperties.Add(completed);
            InputProperties.Add(validity);
            InputProperties.Add(loadedExpires);
            InputProperties.Add(loadedCompleted);
        }

        protected override void Execute(IRuleContext context)
        {
            var expires = (context.InputPropertyValues[_expires] as DateTime?)?.Date;
            var completed = (context.InputPropertyValues[_completed] as DateTime?)?.Date;
            if (context.Target is PersonScreeningEdit { IsNew: false }
                && expires == (context.InputPropertyValues[_loadedExpires] as DateTime?)?.Date
                && completed == (context.InputPropertyValues[_loadedCompleted] as DateTime?)?.Date
                && Equals(context.InputPropertyValues[_validity], context.InputPropertyValues[_loadedValidity]))
                return;
            DateTime? standard = completed is { } done && context.InputPropertyValues[_validity] is int months ? done.AddMonths(months) : null;
            if (expires != standard && string.IsNullOrWhiteSpace(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult(standard is null
                    ? "This screening type has no standard validity. Give a reason for the expiry date, or leave it empty."
                    : "This isn't the standard expiry date. Give a reason, or use the standard date.");
        }
    }
}

public partial class PersonScreeningList : BusinessListBase<PersonScreeningList, PersonScreeningEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonScreeningData> rows, [Inject] IChildDataPortal<PersonScreeningEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>A reference letter (TEAM-22).</summary>
[CslaImplementProperties]
public partial class PersonReferenceEdit : BusinessBase<PersonReferenceEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Referee")]
    [StringLength(200)]
    public partial string RefereeName { get; set; }

    [Display(Name = "Relationship to the member")]
    [StringLength(200)]
    public partial string? Relationship { get; set; }

    [Display(Name = "Contact details")]
    [StringLength(500)]
    public partial string? Contact { get; set; }

    [Display(Name = "Received")]
    public partial DateTime? ReceivedOn { get; set; }

    [Display(Name = "Checked")]
    public partial DateTime? CheckedOn { get; set; }

    /// <summary>Who recorded the check: the Director who first entered its date.</summary>
    public partial string? CheckedByName { get; private set; }

    [Display(Name = "Notes")]
    [StringLength(2000)]
    public partial string? Notes { get; set; }

    public partial int FileCount { get; private set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(RefereeNameProperty) { MessageText = "Enter the referee's name, or remove this row." });
        BusinessRules.AddRule(new NotInFutureRule(ReceivedOnProperty, "It can't be received in the future."));
        BusinessRules.AddRule(new NotInFutureRule(CheckedOnProperty, "It can't be checked in the future."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(RefereeNameProperty, string.Empty);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonReferenceData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(RefereeNameProperty, data.RefereeName);
        LoadProperty(RelationshipProperty, data.Relationship);
        LoadProperty(ContactProperty, data.Contact);
        LoadProperty(ReceivedOnProperty, PersonScreeningEdit.Day(data.ReceivedOn));
        LoadProperty(CheckedOnProperty, PersonScreeningEdit.Day(data.CheckedOn));
        LoadProperty(CheckedByNameProperty, data.CheckedByName);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(VersionProperty, data.Version);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IScreeningDal dal)
        => LoadProperty(IdProperty, await dal.InsertReferenceAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IScreeningDal dal)
        => await dal.UpdateReferenceAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IScreeningDal dal)
        => await dal.DeleteReferenceAsync(personId, ReadProperty(IdProperty), ReadProperty(VersionProperty));

    private PersonReferenceData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(RefereeNameProperty).Trim(), PersonScreeningEdit.Clean(ReadProperty(RelationshipProperty)),
        PersonScreeningEdit.Clean(ReadProperty(ContactProperty)), PersonScreeningEdit.Day(ReadProperty(ReceivedOnProperty)),
        PersonScreeningEdit.Day(ReadProperty(CheckedOnProperty)), null, PersonScreeningEdit.Clean(ReadProperty(NotesProperty)),
        ReadProperty(FileCountProperty), ReadProperty(VersionProperty));
}

public partial class PersonReferenceList : BusinessListBase<PersonReferenceList, PersonReferenceEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonReferenceData> rows, [Inject] IChildDataPortal<PersonReferenceEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>One screening type to choose from, with its standard validity.</summary>
[CslaImplementProperties]
public partial class ScreeningTypeInfo : ReadOnlyBase<ScreeningTypeInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Definition { get; private set; }
    public partial int? ValidityMonths { get; private set; }

    [FetchChild]
    private void FetchChild(ScreeningTypeData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(ValidityMonthsProperty, data.ValidityMonths);
    }
}

/// <summary>The active screening types (a reference list: reading it is not logged).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ScreeningTypeList : ReadOnlyListBase<ScreeningTypeList, ScreeningTypeInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ScreeningTypeList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    public ScreeningTypeInfo? Find(Guid id) => this.FirstOrDefault(t => t.Id == id);

    [Fetch]
    private async Task Fetch([Inject] IScreeningDal dal, [Inject] IChildDataPortal<ScreeningTypeInfo> childPortal)
    {
        var rows = await dal.ListTypesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One row of the screening overview (TEAM-20).</summary>
[CslaImplementProperties]
public partial class ScreeningOverviewInfo : ReadOnlyBase<ScreeningOverviewInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial string? TypeName { get; private set; }
    public partial string Standing { get; private set; }
    public partial DateTime? CompletedOn { get; private set; }
    public partial DateTime? ExpiresOn { get; private set; }
    public partial int ReferenceCount { get; private set; }
    public partial bool PersonNeedsAttention { get; private set; }

    /// <summary>How many references each team member is expected to have (TEAM-23).</summary>
    public partial int ExpectedReferences { get; private set; }

    public bool TooFewReferences => ReferenceCount < ExpectedReferences;

    [FetchChild]
    private void FetchChild(ScreeningOverviewRowData data, int expectedReferences)
    {
        LoadProperty(ExpectedReferencesProperty, expectedReferences);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(StandingProperty, data.Standing);
        LoadProperty(CompletedOnProperty, PersonScreeningEdit.Day(data.CompletedOn));
        LoadProperty(ExpiresOnProperty, PersonScreeningEdit.Day(data.ExpiresOn));
        LoadProperty(ReferenceCountProperty, data.ReferenceCount);
        LoadProperty(PersonNeedsAttentionProperty, data.PersonNeedsAttention);
    }
}

/// <summary>
/// The screening overview for Directors (TEAM-20, TEAM-23): every current team member's
/// screenings, flagging missing, pending, needs review, expiring and expired, and too few
/// references. Access-logged as a report.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ScreeningOverview : ReadOnlyListBase<ScreeningOverview, ScreeningOverviewInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ScreeningOverview), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    /// <param name="name">Part of a name, or empty.</param>
    /// <param name="standing">One of <see cref="ScreeningStanding.All"/>, or empty for any.</param>
    /// <param name="attention">"flagged", "clear" or empty for both.</param>
    [Fetch]
    private async Task Fetch(
        string name,
        string standing,
        string attention,
        [Inject] IScreeningDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ScreeningOverviewInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetOverviewAsync(new ScreeningOverviewCriteria(
            string.IsNullOrWhiteSpace(name) ? null : name,
            string.IsNullOrEmpty(standing) ? null : standing,
            attention switch { "flagged" => true, "clear" => false, _ => null }));
        using (LoadListMode)
        {
            foreach (var row in data.Rows)
                Add(await childPortal.FetchChildAsync(row, data.ExpectedReferences));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Report, RecordType: "person", RecordIds: [.. data.Rows.Select(r => r.PersonId).Distinct()],
            Detail: $"screening overview: standing {(string.IsNullOrEmpty(standing) ? "any" : standing)}, attention {(string.IsNullOrEmpty(attention) ? "any" : attention)}, name {(string.IsNullOrWhiteSpace(name) ? "none" : "given")}"));
        await session.CommitAsync();
    }
}

/// <summary>One of the user's own screenings: its type, and whether it is current (TEAM-18).</summary>
[CslaImplementProperties]
public partial class OwnScreeningInfo : ReadOnlyBase<OwnScreeningInfo>
{
    public partial string TypeName { get; private set; }
    public partial bool IsCurrent { get; private set; }

    [FetchChild]
    private void FetchChild(OwnScreeningData data)
    {
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(IsCurrentProperty, data.IsCurrent);
    }
}

/// <summary>
/// The signed-in user's own screenings, as current or due only (TEAM-18): no dates, results or
/// statuses. Empty when their user isn't linked to a person record. Access-logged when not empty.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class OwnScreeningList : ReadOnlyListBase<OwnScreeningList, OwnScreeningInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(OwnScreeningList), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    [Fetch]
    private async Task Fetch([Inject] IScreeningDal dal, [Inject] ITrainingDal trainings, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<OwnScreeningInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.GetOwnStandingAsync() ?? [];
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0 && await trainings.GetOwnPersonIdAsync() is { } personId)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId],
                Detail: "own screening standing"));
        await session.CommitAsync();
    }
}

/// <summary>Display text for screenings.</summary>
public static class ScreeningText
{
    public static readonly IReadOnlyList<(string Value, string Display)> Statuses =
    [
        (ScreeningStatus.Pending, "Pending"),
        (ScreeningStatus.Cleared, "Cleared"),
        (ScreeningStatus.NeedsReview, "Needs review"),
        (ScreeningStatus.Expired, "Expired"),
    ];

    public static string Standing(string standing) => standing switch
    {
        ScreeningStanding.Current => "Current",
        ScreeningStanding.Expiring => "Expiring soon",
        ScreeningStanding.Expired => "Expired",
        ScreeningStanding.Missing => "Missing",
        ScreeningStanding.Pending => "Pending",
        ScreeningStanding.NeedsReview => "Needs review",
        ScreeningStanding.Replaced => "Redone since",
        _ => standing,
    };

    public static string StandingClass(string standing) => standing switch
    {
        ScreeningStanding.Current => "text-bg-success",
        ScreeningStanding.Expiring or ScreeningStanding.Pending => "text-bg-warning",
        ScreeningStanding.Replaced => "text-bg-secondary",
        _ => "text-bg-danger",
    };
}
