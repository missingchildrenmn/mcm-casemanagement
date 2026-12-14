using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// Something that happened on an inquiry (ACT-1): a call, meeting, research, ... Activities
/// are never deleted; corrections are edits, and the change log keeps the earlier text (ACT-3).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ActivityEdit : BusinessBase<ActivityEdit>
{
    public partial Guid Id { get; private set; }

    public partial Guid? InquiryId { get; private set; }

    public partial Guid? CaseId { get; private set; }

    /// <summary>The inquiry's or case's number, for display.</summary>
    public partial string? ParentNumber { get; private set; }

    [Display(Name = "Kind of activity")]
    public partial Guid TypeId { get; set; }

    /// <summary>The saved type's name, shown even after the type is retired.</summary>
    public partial string? TypeName { get; private set; }

    [Display(Name = "When")]
    public partial DateTimeOffset OccurredAt { get; set; }

    [Display(Name = "Minutes")]
    public partial int? DurationMinutes { get; set; }

    [Display(Name = "Who took part")]
    [StringLength(1000)]
    public partial string? Participants { get; set; }

    [Display(Name = "What happened")]
    [StringLength(20000)]
    public partial string? Narrative { get; set; }

    [Display(Name = "Next steps")]
    [StringLength(4000)]
    public partial string? NextSteps { get; set; }

    [Display(Name = "Source of this information")]
    public partial string? InformationSource { get; set; }

    public partial string? RecordedByName { get; private set; }

    /// <summary>An interpreter was used (ACT-4).</summary>
    [Display(Name = "An interpreter was used")]
    public partial bool InterpreterUsed { get; set; }

    /// <summary>The language interpreted, as a Guid string; optional.</summary>
    [Display(Name = "Language")]
    public partial string? InterpreterLanguageId { get; set; }

    /// <summary>A team member who interpreted, as a Guid string; or empty for an outside interpreter.</summary>
    [Display(Name = "Team member who interpreted")]
    public partial string? InterpreterPersonId { get; set; }

    [Display(Name = "Or an outside interpreter (name or agency)")]
    public partial string? InterpreterName { get; set; }

    /// <summary>The saved language's and team member's names, shown even if they are no longer offered.</summary>
    public partial string? InterpreterLanguageName { get; private set; }
    public partial string? InterpreterPersonName { get; private set; }

    /// <summary>The "passed to agency" type (TIP-3), whose activities name the agency.</summary>
    public partial Guid? AgencyTypeId { get; private set; }

    public bool IsAgency => AgencyTypeId is { } agency && TypeId == agency;

    [Display(Name = "Agency it was passed to")]
    public partial string? AgencyOrganizationId { get; set; }

    [Display(Name = "Person spoken to, if known")]
    public partial string? AgencyPersonId { get; set; }

    [Display(Name = "How")]
    public partial string? AgencyMethod { get; set; }

    [Display(Name = "Agency's reference number")]
    [StringLength(200)]
    public partial string? AgencyReference { get; set; }

    /// <summary>The saved agency's and person's names, shown even if no longer offered.</summary>
    public partial string? AgencyOrganizationName { get; private set; }
    public partial string? AgencyPersonName { get; private set; }

    /// <summary>The organizations a tip can be passed to.</summary>
    public partial ConnectionChoiceList Agencies { get; private set; }

    /// <summary>The activity is on a tip whose source is protected (TIP-2): a reminder when passing it on.</summary>
    public partial bool SourceProtected { get; private set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(TypeIdProperty, "Choose the kind of activity."));
        BusinessRules.AddRule(new NotInFutureRule(OccurredAtProperty, "An activity can't be in the future. Use next steps for what's planned."));
        BusinessRules.AddRule(new OptionalRangeRule(DurationMinutesProperty, 0, 10080, "Enter the minutes it took (up to a week), or leave it empty."));
        BusinessRules.AddRule(new OneOfRule(InformationSourceProperty, InquiryValues.Sources, allowEmpty: true, "Choose where this came from."));
        BusinessRules.AddRule(new OutsideInterpreterRule(InterpreterNameProperty, InterpreterUsedProperty, InterpreterPersonIdProperty));
        BusinessRules.AddRule(new Dependency(InterpreterUsedProperty, InterpreterNameProperty));
        BusinessRules.AddRule(new Dependency(InterpreterPersonIdProperty, InterpreterNameProperty));
        BusinessRules.AddRule(new AgencyRule(AgencyOrganizationIdProperty, TypeIdProperty, AgencyTypeIdProperty));
        BusinessRules.AddRule(new Dependency(TypeIdProperty, AgencyOrganizationIdProperty));
        BusinessRules.AddRule(new AgencyOnlyRule(TypeIdProperty, AgencyTypeIdProperty,
            AgencyOrganizationIdProperty, AgencyPersonIdProperty, AgencyMethodProperty, AgencyReferenceProperty));
        BusinessRules.AddRule(new PersonOrganizationEdit.GuidChoiceRule(AgencyOrganizationIdProperty, required: false, "Choose the agency from the list."));
        BusinessRules.AddRule(new PersonOrganizationEdit.GuidChoiceRule(AgencyPersonIdProperty, required: false, "Choose the person from the list."));
        BusinessRules.AddRule(new OneOfRule(AgencyMethodProperty, InquiryValues.AgencyMethods, allowEmpty: true, "Choose how it was passed on."));
    }

    /// <summary>
    /// Another kind of activity has no agency: what was entered for one is cleared when the type
    /// changes, so a hidden field can't hold up the save (and the data layer drops it anyway).
    /// </summary>
    private sealed class AgencyOnlyRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _agencyType;
        private readonly Csla.Core.IPropertyInfo[] _fields;

        public AgencyOnlyRule(Csla.Core.IPropertyInfo type, Csla.Core.IPropertyInfo agencyType, params Csla.Core.IPropertyInfo[] fields)
            : base(type)
        {
            _agencyType = agencyType;
            _fields = fields;
            InputProperties.Add(type);
            InputProperties.Add(agencyType);
            foreach (var field in fields)
            {
                InputProperties.Add(field);
                AffectedProperties.Add(field);
            }
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_agencyType] is Guid agency && context.InputPropertyValues[PrimaryProperty!] is Guid type && type == agency)
                return;
            foreach (var field in _fields)
            {
                if (context.InputPropertyValues[field] is not null)
                    context.AddOutValue(field, null);
            }
        }
    }

    /// <summary>A tip passed to an agency names the agency (TIP-3).</summary>
    private sealed class AgencyRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _type;
        private readonly Csla.Core.IPropertyInfo _agencyType;

        public AgencyRule(Csla.Core.IPropertyInfo organization, Csla.Core.IPropertyInfo type, Csla.Core.IPropertyInfo agencyType)
            : base(organization)
        {
            _type = type;
            _agencyType = agencyType;
            InputProperties.Add(organization);
            InputProperties.Add(type);
            InputProperties.Add(agencyType);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_agencyType] is Guid agency && context.InputPropertyValues[_type] is Guid type
                && type == agency && string.IsNullOrEmpty(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Choose the agency the tip was passed to.");
        }
    }

    /// <summary>
    /// The outside interpreter's name is checked only while it is used (an interpreter, and no team
    /// member chosen); otherwise it is ignored when saved, so it can't block the save unseen.
    /// </summary>
    private sealed class OutsideInterpreterRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _used;
        private readonly Csla.Core.IPropertyInfo _person;

        public OutsideInterpreterRule(Csla.Core.IPropertyInfo name, Csla.Core.IPropertyInfo used, Csla.Core.IPropertyInfo person)
            : base(name)
        {
            _used = used;
            _person = person;
            InputProperties.Add(name);
            InputProperties.Add(used);
            InputProperties.Add(person);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_used] is true
                && string.IsNullOrWhiteSpace(context.InputPropertyValues[_person] as string)
                && context.InputPropertyValues[PrimaryProperty!] is string { Length: > 200 })
                context.AddErrorResult("Keep the name to 200 characters.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    /// <summary>A new activity on an inquiry.</summary>
    [Create]
    private async Task CreateForInquiry(Guid inquiryId, [Inject] IInquiryDal inquiries, [Inject] IActivityDal activities,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        var inquiry = await inquiries.GetAsync(inquiryId)
            ?? throw new RecordNotFoundException("This inquiry doesn't exist, or you can't see it.");
        LoadProperty(InquiryIdProperty, inquiry.Id);
        LoadProperty(ParentNumberProperty, inquiry.Number);
        LoadProperty(SourceProtectedProperty, inquiry.Tip?.SourceProtected == true);
        await LoadAgencyTypeAsync(activities, choicePortal, null);
        await StartAsync();
    }

    /// <summary>A new activity on a case (ACT-1); needs edit access to the case, checked again on save.</summary>
    [Create]
    private async Task CreateForCase(string kind, Guid caseId, [Inject] ICaseDal cases, [Inject] IActivityDal activities,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        if (kind != RecordRef.Case)
            throw new ArgumentOutOfRangeException(nameof(kind));
        var c = await cases.GetVisibleAsync(caseId);
        if (c is not { CanEdit: true })
            throw new RecordNotFoundException("This case doesn't exist, or you can't add activities to it.");
        LoadProperty(CaseIdProperty, c.Id);
        LoadProperty(ParentNumberProperty, c.Number);
        await LoadAgencyTypeAsync(activities, choicePortal, null);
        await StartAsync();
    }

    private async Task LoadAgencyTypeAsync(IActivityDal activities, IChildDataPortal<ConnectionChoiceList> choicePortal, Guid? activityId)
    {
        LoadProperty(AgencyTypeIdProperty,
            (await activities.ListTypesAsync(forCase: true)).FirstOrDefault(t => t.Code == InquiryValues.ActivityPassedToAgency)?.Id);
        LoadProperty(AgenciesProperty, await choicePortal.FetchChildAsync(await activities.ListAgencyChoicesAsync(activityId)));
    }

    private async Task StartAsync()
    {
        var now = DateTimeOffset.UtcNow;
        LoadProperty(OccurredAtProperty, new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero));
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IActivityDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "activity", RecordIds: [id], Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This activity doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(ParentNumberProperty, data.ParentNumber);
        LoadProperty(TypeIdProperty, data.TypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(OccurredAtProperty, data.OccurredAt);
        LoadProperty(DurationMinutesProperty, data.DurationMinutes);
        LoadProperty(ParticipantsProperty, data.Participants);
        LoadProperty(NarrativeProperty, data.Narrative);
        LoadProperty(NextStepsProperty, data.NextSteps);
        LoadProperty(InformationSourceProperty, data.InformationSource);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(InterpreterUsedProperty, data.Interpreter is not null);
        LoadProperty(InterpreterLanguageIdProperty, data.Interpreter?.LanguageId?.ToString());
        LoadProperty(InterpreterPersonIdProperty, data.Interpreter?.PersonId?.ToString());
        LoadProperty(InterpreterNameProperty, data.Interpreter?.Name);
        LoadProperty(InterpreterLanguageNameProperty, data.Interpreter?.LanguageName);
        LoadProperty(InterpreterPersonNameProperty, data.Interpreter?.PersonName);
        LoadProperty(AgencyOrganizationIdProperty, data.Agency?.OrganizationId.ToString());
        LoadProperty(AgencyPersonIdProperty, data.Agency?.PersonId?.ToString());
        LoadProperty(AgencyMethodProperty, data.Agency?.Method);
        LoadProperty(AgencyReferenceProperty, data.Agency?.Reference);
        LoadProperty(AgencyOrganizationNameProperty, data.Agency?.OrganizationName);
        LoadProperty(AgencyPersonNameProperty, data.Agency?.PersonName);
        LoadProperty(SourceProtectedProperty, data.SourceProtected);
        await LoadAgencyTypeAsync(dal, choicePortal, id);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "activity", RecordIds: [id], CaseId: data.CaseId));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IActivityDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IActivityDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));

    private ActivityData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(InquiryIdProperty), ReadProperty(CaseIdProperty), null,
        ReadProperty(TypeIdProperty), ReadProperty(OccurredAtProperty), ReadProperty(DurationMinutesProperty),
        HelpRequestEdit.Clean(ReadProperty(ParticipantsProperty)), HelpRequestEdit.Clean(ReadProperty(NarrativeProperty)),
        HelpRequestEdit.Clean(ReadProperty(NextStepsProperty)), HelpRequestEdit.Blank(ReadProperty(InformationSourceProperty)),
        null, ReadProperty(VersionProperty), null,
        ReadProperty(InterpreterUsedProperty)
            ? new ActivityInterpreterData(
                Guid.TryParse(ReadProperty(InterpreterLanguageIdProperty), out var language) ? language : null,
                Guid.TryParse(ReadProperty(InterpreterPersonIdProperty), out var person) ? person : null,
                HelpRequestEdit.Clean(ReadProperty(InterpreterNameProperty)))
            : null,
        IsAgency && Guid.TryParse(ReadProperty(AgencyOrganizationIdProperty), out var organization)
            ? new ActivityAgencyData(organization, Guid.TryParse(ReadProperty(AgencyPersonIdProperty), out var contact) ? contact : null,
                HelpRequestEdit.Blank(ReadProperty(AgencyMethodProperty)), HelpRequestEdit.Clean(ReadProperty(AgencyReferenceProperty)))
            : null);
}

/// <summary>The people at an agency, as the person a tip was passed to (TIP-3); and the activity's own.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AgencyContactList : ReadOnlyListBase<AgencyContactList, LookupInfo>
{
    public IReadOnlyList<(string Value, string Display)> Choices => [.. this.Select(x => (x.Id.ToString(), x.Name))];

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AgencyContactList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    /// <param name="activityId">The activity being changed, or <see cref="Guid.Empty"/> for a new one.</param>
    [Fetch]
    private async Task Fetch(Guid organizationId, Guid activityId, [Inject] IActivityDal dal, [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = await dal.ListAgencyContactsAsync(organizationId, activityId == Guid.Empty ? null : activityId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}