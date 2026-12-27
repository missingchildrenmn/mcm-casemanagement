using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>
/// The intake team's decision on an intake or a help request (CASE-1, CASE-2, INQ-6). Accepting
/// opens a case with the next case number and its opening category, and puts everything on the
/// inquiry's intake form on it (INQ-13).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class IntakeEdit : BusinessBase<IntakeEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid InquiryId { get; private set; }
    public partial string InquiryNumber { get; private set; }
    public partial string? AboutName { get; private set; }
    public partial string? PoliceAgency { get; private set; }
    public partial string? PoliceCaseNumber { get; private set; }

    [Display(Name = "Decision")]
    public partial string Decision { get; set; }

    [Display(Name = "Reason")]
    [StringLength(4000)]
    public partial string Reason { get; set; }

    [Display(Name = "Assessment")]
    [StringLength(20000)]
    public partial string? Assessment { get; set; }

    [Display(Name = "Referred to")]
    [StringLength(500)]
    public partial string? ReferredTo { get; set; }

    [Display(Name = "Case category")]
    public partial Guid? OpeningCategoryId { get; set; }

    [Display(Name = "Missing since")]
    public partial DateTime? MissingSince { get; set; }

    [Display(Name = "Reported to police on")]
    public partial DateTime? ReportedOn { get; set; }

    /// <summary>
    /// The people on the intake form who aren't linked to a person record yet, and who each one is:
    /// accepting puts them on the case.
    /// </summary>
    public partial IntakePersonList People { get; private set; }

    /// <summary>The form says something about the missing person, but not who they are.</summary>
    public partial string? NameNeeded { get; private set; }

    /// <summary>The case the accepted intake opened, after saving.</summary>
    public partial Guid? CaseId { get; private set; }

    public partial string? CaseNumber { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(DecisionProperty) { MessageText = "Choose accept, decline or refer." });
        BusinessRules.AddRule(new Required(ReasonProperty) { MessageText = "Give the reason for the decision." });
        BusinessRules.AddRule(new RequiredWhenDecision(OpeningCategoryIdProperty, DecisionProperty, IntakeDecisions.Accept,
            "Choose the case's category."));
        BusinessRules.AddRule(new RequiredWhenDecision(ReferredToProperty, DecisionProperty, IntakeDecisions.Refer,
            "Say who it was referred to."));
        BusinessRules.AddRule(new Dependency(DecisionProperty, OpeningCategoryIdProperty, ReferredToProperty));
        BusinessRules.AddRule(new PeopleKnown(DecisionProperty, NameNeededProperty, PeopleProperty));
        // The dates only count for an accept: the form hides them for decline and refer.
        BusinessRules.AddRule(new ReportedAfterMissing(ReportedOnProperty, MissingSinceProperty, DecisionProperty));
        BusinessRules.AddRule(new Dependency(MissingSinceProperty, ReportedOnProperty));
        BusinessRules.AddRule(new Dependency(DecisionProperty, ReportedOnProperty));
    }

    protected override void OnChildChanged(Csla.Core.ChildChangedEventArgs e)
    {
        // Who someone on the form is decides whether the intake can be accepted. Checked before the
        // event goes out, because the page works out then whether it can be saved.
        BusinessRules.CheckRules(DecisionProperty);
        base.OnChildChanged(e);
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(IntakeEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Intake));
        BusinessRules.AddRule(typeof(IntakeEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Intake));
    }

    [Create]
    private async Task Create(Guid inquiryId, [Inject] IIntakeDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<IntakePersonList> peoplePortal)
    {
        var inquiry = await dal.GetInquiryAsync(inquiryId);
        if (inquiry is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "inquiry", RecordIds: [inquiryId]));
            throw new RecordNotFoundException("That inquiry doesn't exist, or you can't see it.");
        }
        // The form shows the inquiry's subject and police case number.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "inquiry", RecordIds: [inquiryId]));
        if (!inquiry.TakesDecision)
            throw new ChangeRefusedException(IntakeDecisions.WrongType);
        LoadProperty(InquiryIdProperty, inquiry.Id);
        LoadProperty(InquiryNumberProperty, inquiry.Number);
        LoadProperty(AboutNameProperty, inquiry.AboutName);
        LoadProperty(PoliceAgencyProperty, inquiry.PoliceAgency);
        LoadProperty(PoliceCaseNumberProperty, inquiry.PoliceCaseNumber);
        LoadProperty(MissingSinceProperty, inquiry.MissingOn?.ToDateTime(TimeOnly.MinValue));
        // Once it opened a case, nothing is accepted (or carried over) again.
        LoadProperty(NameNeededProperty, inquiry.HasAcceptedIntake ? null : inquiry.NameNeeded);
        LoadProperty(PeopleProperty, await peoplePortal.FetchChildAsync(inquiry.HasAcceptedIntake ? [] : inquiry.People ?? []));
        // Already opened a case: it can still be declined or referred again, never accepted twice.
        // CSLA starts string properties at "", so a new intake loads "no case yet" explicitly.
        LoadProperty(CaseNumberProperty, null);
        LoadProperty(DecisionProperty, inquiry.HasAcceptedIntake ? string.Empty : IntakeDecisions.Accept);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IIntakeDal dal)
    {
        var result = await dal.RecordAsync(new IntakeData(
            ReadProperty(InquiryIdProperty), ReadProperty(DecisionProperty), ReadProperty(ReasonProperty),
            ReadProperty(AssessmentProperty), ReadProperty(ReferredToProperty), ReadProperty(OpeningCategoryIdProperty),
            CaseDates.ToDate(ReadProperty(MissingSinceProperty)), CaseDates.ToDate(ReadProperty(ReportedOnProperty)),
            [.. ReadProperty(PeopleProperty).Select(p => p.ToChoice())]));
        await FieldManager.UpdateChildrenAsync();
        LoadProperty(IdProperty, result.IntakeId);
        LoadProperty(CaseIdProperty, result.CaseId);
        LoadProperty(CaseNumberProperty, result.CaseNumber);
    }

    /// <summary>
    /// A case is about someone, so without a name on the form it can't be accepted yet; and everyone
    /// on the form who may already be on record is chosen or ruled out first.
    /// </summary>
    private sealed class PeopleKnown : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _needed;
        private readonly Csla.Core.IPropertyInfo _people;

        public PeopleKnown(Csla.Core.IPropertyInfo decision, Csla.Core.IPropertyInfo needed, Csla.Core.IPropertyInfo people)
            : base(decision)
        {
            _needed = needed;
            _people = people;
            InputProperties.Add(decision);
            InputProperties.Add(needed);
            InputProperties.Add(people);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] as string != IntakeDecisions.Accept)
                return;
            if (context.InputPropertyValues[_needed] is string { Length: > 0 } needed)
                context.AddErrorResult(needed);
            else if (context.InputPropertyValues[_people] is IntakePersonList people
                && people.FirstOrDefault(p => string.IsNullOrEmpty(p.Choice)) is { } open)
                context.AddErrorResult($"Say who {open.FullName} is: someone already recorded, or a new person.");
        }
    }

    /// <summary>A value required only for one decision.</summary>
    private sealed class RequiredWhenDecision : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _decision;
        private readonly string _when;
        private readonly string _message;

        public RequiredWhenDecision(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo decision, string when, string message)
            : base(primary)
        {
            _decision = decision;
            _when = when;
            _message = message;
            InputProperties.Add(primary);
            InputProperties.Add(decision);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_decision] as string != _when)
                return;
            var value = context.InputPropertyValues[PrimaryProperty!];
            if (value is null || (value is string text && string.IsNullOrWhiteSpace(text)))
                context.AddErrorResult(_message);
        }
    }

    private sealed class ReportedAfterMissing : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _missing;
        private readonly Csla.Core.IPropertyInfo _decision;

        public ReportedAfterMissing(Csla.Core.IPropertyInfo reported, Csla.Core.IPropertyInfo missing, Csla.Core.IPropertyInfo decision)
            : base(reported)
        {
            _missing = missing;
            _decision = decision;
            InputProperties.Add(reported);
            InputProperties.Add(missing);
            InputProperties.Add(decision);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_decision] as string == IntakeDecisions.Accept
                && context.InputPropertyValues[PrimaryProperty!] is DateTime reported
                && context.InputPropertyValues[_missing] is DateTime missing && reported.Date < missing.Date)
                context.AddErrorResult("The report date can't be before the missing-since date.");
        }
    }
}

/// <summary>One intake of an inquiry, as its page lists it.</summary>
[CslaImplementProperties]
public partial class IntakeInfo : ReadOnlyBase<IntakeInfo>
{
    public partial Guid Id { get; private set; }
    public partial DateTime AssessedAt { get; private set; }
    public partial string Decision { get; private set; }
    public partial string Reason { get; private set; }
    public partial string? Assessment { get; private set; }
    public partial string? ReferredTo { get; private set; }
    public partial string? RecordedBy { get; private set; }
    public partial Guid? CaseId { get; private set; }
    public partial string? CaseNumber { get; private set; }

    public string DecisionName => IntakeDecisions.DisplayName(Decision);

    [FetchChild]
    private void FetchChild(IntakeSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(AssessedAtProperty, data.AssessedAt);
        LoadProperty(DecisionProperty, data.Decision);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(AssessmentProperty, data.Assessment);
        LoadProperty(ReferredToProperty, data.ReferredTo);
        LoadProperty(RecordedByProperty, data.RecordedBy);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(CaseNumberProperty, data.CaseNumber);
    }
}

/// <summary>The intakes of an inquiry (CASE-1), read with the inquiry.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class IntakeList : ReadOnlyListBase<IntakeList, IntakeInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(IntakeList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid inquiryId, [Inject] IIntakeDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<IntakeInfo> childPortal)
    {
        var rows = await dal.ListForInquiryAsync(inquiryId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "intake", RecordIds: [.. rows.Select(r => r.Id)]));
    }
}

/// <summary>A case category to choose, with the definition shown while choosing (CASE-22).</summary>
[CslaImplementProperties]
public partial class CategoryChoice : ReadOnlyBase<CategoryChoice>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Definition { get; private set; }

    [FetchChild]
    private void FetchChild(CategoryChoiceData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
    }
}

/// <summary>The active case categories (a reference list: reading it isn't access-logged).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class CategoryChoiceList : ReadOnlyListBase<CategoryChoiceList, CategoryChoice>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(CategoryChoiceList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    public CategoryChoice? Find(Guid? id) => id is null ? null : this.FirstOrDefault(c => c.Id == id);

    [Fetch]
    private async Task Fetch([Inject] IIntakeDal dal, [Inject] IChildDataPortal<CategoryChoice> childPortal)
    {
        var rows = await dal.ListCategoriesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
