using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Core;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>
/// A person, with their other names, languages and contact methods (PER-1, PER-2, PER-11).
/// Nothing here labels a person (PER-10): notes are factual. The one flag, do-not-disclose (PER-8),
/// is an instruction about the person's details, not a judgment about them.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonEdit : BusinessBase<PersonEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Given name")]
    [StringLength(100)]
    public partial string GivenName { get; set; }

    [Display(Name = "Family name")]
    [StringLength(100)]
    public partial string FamilyName { get; set; }

    /// <summary>Date part only; the time is ignored.</summary>
    [Display(Name = "Date of birth")]
    public partial DateTime? BirthDate { get; set; }

    [Display(Name = "Approximate birth year")]
    public partial int? BirthYear { get; set; }

    [Display(Name = "Gender")]
    public partial string? Gender { get; set; }

    [Display(Name = "Needs an interpreter")]
    public partial bool InterpreterNeeded { get; set; }

    [Display(Name = "Notes")]
    [StringLength(4000)]
    public partial string? Notes { get; set; }

    /// <summary>PER-8: the person's whereabouts and contact details must not be shared.</summary>
    [Display(Name = "Do not disclose")]
    public partial bool DoNotDisclose { get; set; }

    [Display(Name = "Why")]
    [StringLength(2000)]
    public partial string? DoNotDiscloseReason { get; set; }

    /// <summary>Row version, so a stale copy can't overwrite someone else's save.</summary>
    public partial long Version { get; private set; }

    public partial PersonAliasList Aliases { get; private set; }

    public partial PersonLanguageList Languages { get; private set; }

    public partial ContactMethodList ContactMethods { get; private set; }

    /// <summary>
    /// Whether this user may see the person's client side (date of birth, notes, other names,
    /// tasks, files, history). False for a team member unless the user is a Director, and for
    /// the user's own record (TEAM-8, TEAM-9, TEAM-11); those fields then arrive empty.
    /// </summary>
    public partial bool ClientDataVisible { get; private set; }

    /// <summary>Whether this user may change the record (checked again in SQL).</summary>
    public partial bool CanEdit { get; private set; }

    public string FullName => PersonValues.FullName(GivenName, FamilyName);

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NameRequiredRule(GivenNameProperty, FamilyNameProperty));
        BusinessRules.AddRule(new Dependency(FamilyNameProperty, GivenNameProperty));
        BusinessRules.AddRule(new BirthDateRule(BirthDateProperty));
        BusinessRules.AddRule(new BirthYearRule(BirthYearProperty, BirthDateProperty));
        BusinessRules.AddRule(new Dependency(BirthDateProperty, BirthYearProperty));
        BusinessRules.AddRule(new OneOfRule(GenderProperty, PersonValues.Genders, allowEmpty: true, "Choose a gender from the list, or leave it empty."));
        BusinessRules.AddRule(new LanguagesRule(LanguagesProperty));
        BusinessRules.AddRule(new ReasonNeedsFlagRule(DoNotDiscloseReasonProperty, DoNotDiscloseProperty));
        BusinessRules.AddRule(new Dependency(DoNotDiscloseProperty, DoNotDiscloseReasonProperty));
    }

    /// <summary>PER-8: a do-not-disclose reason goes with the flag, so one without it isn't quietly dropped.</summary>
    private sealed class ReasonNeedsFlagRule : BusinessRule
    {
        private readonly IPropertyInfo flag;

        public ReasonNeedsFlagRule(IPropertyInfo reason, IPropertyInfo flag)
            : base(reason)
        {
            this.flag = flag;
            InputProperties.Add(reason);
            InputProperties.Add(flag);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[flag] is not true && !string.IsNullOrWhiteSpace(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Tick do not disclose, or clear the reason.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        // Who may see or change a particular person is decided in SQL (mcm.can_see_person);
        // these keep everyone else (Administrator, Reporter) out before any query runs.
        BusinessRules.AddRule(typeof(PersonEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PersonEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PersonEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
        // No delete: people are merged (stage 9), never deleted in normal use, so there is no
        // delete operation at all.
    }

    protected override void OnChildChanged(ChildChangedEventArgs e)
    {
        // Checked before the event goes out, because the page works out then whether it can be saved.
        if (e.ChildObject is PersonLanguageEdit or PersonLanguageList)
            BusinessRules.CheckRules(LanguagesProperty);
        base.OnChildChanged(e);
    }

    [Create]
    private async Task Create(
        [Inject] IChildDataPortal<PersonAliasList> aliasesPortal,
        [Inject] IChildDataPortal<PersonLanguageList> languagesPortal,
        [Inject] IChildDataPortal<ContactMethodList> contactsPortal)
    {
        LoadProperty(AliasesProperty, await aliasesPortal.CreateChildAsync());
        LoadProperty(LanguagesProperty, await languagesPortal.CreateChildAsync());
        LoadProperty(ContactMethodsProperty, await contactsPortal.CreateChildAsync());
        LoadProperty(ClientDataVisibleProperty, true);
        LoadProperty(CanEditProperty, true);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(
        Guid id,
        [Inject] IPersonDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonAliasList> aliasesPortal,
        [Inject] IChildDataPortal<PersonLanguageList> languagesPortal,
        [Inject] IChildDataPortal<ContactMethodList> contactsPortal)
    {
        // One unit of work, so the access-log entry shares the read's request id (AUD-2).
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "person", RecordIds: [id], Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This person doesn't exist, or you can't see them.");
        }

        LoadProperty(IdProperty, data.Id);
        LoadProperty(GivenNameProperty, data.GivenName);
        LoadProperty(FamilyNameProperty, data.FamilyName);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(GenderProperty, data.Gender);
        LoadProperty(InterpreterNeededProperty, data.InterpreterNeeded);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
        LoadProperty(DoNotDiscloseReasonProperty, data.DoNotDiscloseReason);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(ClientDataVisibleProperty, data.ClientDataVisible);
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(AliasesProperty, await aliasesPortal.FetchChildAsync(data.Aliases));
        LoadProperty(LanguagesProperty, await languagesPortal.FetchChildAsync(data.Languages));
        LoadProperty(ContactMethodsProperty, await contactsPortal.FetchChildAsync(data.ContactMethods));

        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [id]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IPersonDal dal, [Inject] IDalSessionFactory sessions)
    {
        // The person and all their rows are saved in one transaction.
        await using var session = await sessions.BeginAsync();
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        await FieldManager.UpdateChildrenAsync(id);
        LoadProperty(VersionProperty, version);
        await session.CommitAsync();
    }

    [Update]
    private async Task Update([Inject] IPersonDal dal, [Inject] IDalSessionFactory sessions)
    {
        // The person row is always updated, even when only a phone or language changed, so the
        // version check covers the whole record.
        await using var session = await sessions.BeginAsync();
        var version = await dal.UpdateAsync(ToData());
        await FieldManager.UpdateChildrenAsync(ReadProperty(IdProperty));
        LoadProperty(VersionProperty, version);
        await session.CommitAsync();
    }

    private PersonData ToData() => new(
        ReadProperty(IdProperty),
        ReadProperty(GivenNameProperty).Trim(),
        ReadProperty(FamilyNameProperty).Trim(),
        ReadProperty(BirthDateProperty)?.Date,
        ReadProperty(BirthYearProperty),
        string.IsNullOrEmpty(ReadProperty(GenderProperty)) ? null : ReadProperty(GenderProperty),
        ReadProperty(InterpreterNeededProperty),
        string.IsNullOrWhiteSpace(ReadProperty(NotesProperty)) ? null : ReadProperty(NotesProperty)!.Trim(),
        ReadProperty(VersionProperty),
        [], [], [],
        DoNotDisclose: ReadProperty(DoNotDiscloseProperty),
        DoNotDiscloseReason: ReadProperty(DoNotDiscloseProperty) && !string.IsNullOrWhiteSpace(ReadProperty(DoNotDiscloseReasonProperty))
            ? ReadProperty(DoNotDiscloseReasonProperty)!.Trim() : null);

    /// <summary>At most one primary language, and each language listed once (PER-11).</summary>
    private sealed class LanguagesRule : BusinessRule
    {
        public LanguagesRule(IPropertyInfo primary)
            : base(primary)
        {
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is not PersonLanguageList list)
                return;
            if (list.Count(l => l.IsPrimary) > 1)
                context.AddErrorResult("Mark only one language as the primary language.");
            if (list.Where(l => l.LanguageId != Guid.Empty).GroupBy(l => l.LanguageId).Any(g => g.Count() > 1))
                context.AddErrorResult("Each language can be listed only once.");
        }
    }
}
