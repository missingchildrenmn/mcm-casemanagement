using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Who takes part in a case (CASE-4), adult or minor (CASE-18), the missing-person profile
// (CASE-5) and external references (CASE-6). Reading needs the case to be visible and changing
// needs edit access, both checked in SQL.

/// <summary>Adult or minor, worked out from the birth date (or year) and the day the person went missing (CASE-18).</summary>
public static class AgeGroupRules
{
    public const int AdultAge = 18;

    /// <summary>Adult, minor, or null when it can't be told (no birth date, or only a birth year 18 years back).</summary>
    public static string? WorkOut(DateOnly? birthDate, int? birthYear, DateOnly onDate)
    {
        if (birthDate is { } born)
        {
            // By month and day, so a 29 February birthday comes round on 1 March in other years.
            var age = onDate.Year - born.Year;
            if (onDate.Month < born.Month || (onDate.Month == born.Month && onDate.Day < born.Day))
                age--;
            return age >= AdultAge ? AgeGroups.Adult : AgeGroups.Minor;
        }
        if (birthYear is { } year)
        {
            // With only the year, someone born 18 years before could be either.
            var years = onDate.Year - year;
            return years > AdultAge ? AgeGroups.Adult : years < AdultAge ? AgeGroups.Minor : null;
        }
        return null;
    }

    public static string DisplayName(string? group) => group switch
    {
        AgeGroups.Adult => "Adult",
        AgeGroups.Minor => "Minor",
        _ => "Not known",
    };
}

/// <summary>A person on a case, with their role (CASE-4) and, for a subject, adult or minor (CASE-18).</summary>
[CslaImplementProperties]
public partial class CaseParticipantInfo : ReadOnlyBase<CaseParticipantInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial string Role { get; private set; }
    public partial DateTime? FromOn { get; private set; }
    public partial DateTime? ToOn { get; private set; }
    public partial string? Notes { get; private set; }
    public partial bool IsTipContact { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    /// <summary>Adult, minor or null (not known), for a subject; null for anyone else.</summary>
    public partial string? AgeGroup { get; private set; }

    /// <summary>Whether a case worker set adult or minor by hand (it couldn't be worked out).</summary>
    public partial bool AgeGroupSetByHand { get; private set; }
    public partial string? AgeGroupReason { get; private set; }

    public bool IsSubject => Role == ParticipantRoles.Subject;

    public string RoleName => ParticipantRoles.DisplayName(Role);

    [FetchChild]
    private void FetchChild(CaseParticipantData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(RoleProperty, data.Role);
        LoadProperty(FromOnProperty, CaseDates.ToDateTime(data.FromOn));
        LoadProperty(ToOnProperty, CaseDates.ToDateTime(data.ToOn));
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(IsTipContactProperty, data.IsTipContact);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
        var workedOut = data.Role == ParticipantRoles.Subject
            ? AgeGroupRules.WorkOut(data.BirthDate, data.BirthYear, data.AgeOnDate)
            : null;
        var byHand = data.Role == ParticipantRoles.Subject && workedOut is null && data.AgeGroup is not null;
        LoadProperty(AgeGroupProperty, workedOut ?? (byHand ? data.AgeGroup : null));
        LoadProperty(AgeGroupSetByHandProperty, byHand);
        LoadProperty(AgeGroupReasonProperty, byHand ? data.AgeGroupReason : null);
    }
}

public partial class CaseParticipantList : ReadOnlyListBase<CaseParticipantList, CaseParticipantInfo>
{
    public IEnumerable<CaseParticipantInfo> Subjects => this.Where(p => p.IsSubject);

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CaseParticipantData> rows, [Inject] IChildDataPortal<CaseParticipantInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A number another agency uses for the case (CASE-6).</summary>
[CslaImplementProperties]
public partial class ExternalReferenceInfo : ReadOnlyBase<ExternalReferenceInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Kind { get; private set; }
    public partial string? Agency { get; private set; }
    public partial string ReferenceNumber { get; private set; }
    public partial string? Notes { get; private set; }

    public string KindName => ExternalReferenceKinds.DisplayName(Kind);

    [FetchChild]
    private void FetchChild(ExternalReferenceData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(AgencyProperty, data.Agency);
        LoadProperty(ReferenceNumberProperty, data.ReferenceNumber);
        LoadProperty(NotesProperty, data.Notes);
    }
}

public partial class ExternalReferenceList : ReadOnlyListBase<ExternalReferenceList, ExternalReferenceInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ExternalReferenceData> rows, [Inject] IChildDataPortal<ExternalReferenceInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// Adds a person to a case or changes their part in it (CASE-4). Adult or minor is set by hand
/// only for a subject whose age can't be worked out, with a reason (CASE-18).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseParticipantEdit : BusinessBase<CaseParticipantEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid CaseId { get; private set; }

    [Display(Name = "Person")]
    public partial Guid? PersonId { get; set; }
    public partial string? PersonName { get; set; }

    [Display(Name = "Role on the case")]
    public partial string Role { get; set; }

    [Display(Name = "From")]
    public partial DateTime? FromOn { get; set; }

    [Display(Name = "To")]
    public partial DateTime? ToOn { get; set; }

    [Display(Name = "Notes")]
    public partial string? Notes { get; set; }

    [Display(Name = "Tip contact (tips about the case go to them)")]
    public partial bool IsTipContact { get; set; }

    /// <summary>Adult or minor set by hand; empty for none.</summary>
    [Display(Name = "Adult or minor")]
    public partial string AgeGroup { get; set; }

    [Display(Name = "Why it's set by hand")]
    public partial string? AgeGroupReason { get; set; }

    /// <summary>Adult or minor as worked out from the person's birth date (null when it can't be).</summary>
    public partial string? WorkedOutAgeGroup { get; private set; }

    public partial long Version { get; private set; }

    /// <summary>The user is the case's lead contact or a Director, so may choose its tip contacts (CASE-31).</summary>
    public partial bool CanChooseTipContacts { get; private set; }

    /// <summary>Whether adult or minor may be set by hand: an existing subject whose age can't be worked out.</summary>
    public bool CanSetAgeGroup => !IsNew && Role == ParticipantRoles.Subject && WorkedOutAgeGroup is null;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(PersonIdProperty) { MessageText = "Choose the person." });
        BusinessRules.AddRule(new Required(RoleProperty) { MessageText = "Choose their role on the case." });
        BusinessRules.AddRule(new DateNotBefore(ToOnProperty, FromOnProperty, "The end date can't be before the start date."));
        BusinessRules.AddRule(new Dependency(FromOnProperty, ToOnProperty));
        BusinessRules.AddRule(new LawEnforcementIsTipContact(RoleProperty, IsTipContactProperty));
        BusinessRules.AddRule(new MayChooseTipContacts(IsTipContactProperty, CanChooseTipContactsProperty));
        BusinessRules.AddRule(new HandSetAgeGroup(AgeGroupProperty, RoleProperty, WorkedOutAgeGroupProperty));
        BusinessRules.AddRule(new ReasonForAgeGroup(AgeGroupReasonProperty, AgeGroupProperty));
        BusinessRules.AddRule(new Dependency(RoleProperty, AgeGroupProperty));
        BusinessRules.AddRule(new Dependency(AgeGroupProperty, AgeGroupReasonProperty));
        BusinessRules.AddRule(new Dependency(RoleProperty, AgeGroupReasonProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(CaseParticipantEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(CaseParticipantEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(CaseParticipantEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Create]
    private async Task Create(Guid caseId, [Inject] ICaseParticipantDal dal)
    {
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(CanChooseTipContactsProperty, await dal.CanChooseTipContactsAsync(caseId));
        LoadProperty(PersonNameProperty, null);
        LoadProperty(NotesProperty, null);
        LoadProperty(AgeGroupReasonProperty, null);
        LoadProperty(WorkedOutAgeGroupProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid caseId, Guid participantId, [Inject] ICaseParticipantDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(caseId, participantId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That participant doesn't exist, or you can't see the case.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(RoleProperty, data.Role);
        LoadProperty(FromOnProperty, CaseDates.ToDateTime(data.FromOn));
        LoadProperty(ToOnProperty, CaseDates.ToDateTime(data.ToOn));
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(IsTipContactProperty, data.IsTipContact);
        // Worked out whatever the role, so a role changed to subject still uses the birth date; a
        // value set by hand earlier is dropped once the age can be worked out.
        var workedOut = AgeGroupRules.WorkOut(data.BirthDate, data.BirthYear, data.AgeOnDate);
        var handSet = workedOut is null && data.Role == ParticipantRoles.Subject ? data.AgeGroup : null;
        LoadProperty(AgeGroupProperty, handSet ?? string.Empty);
        LoadProperty(AgeGroupReasonProperty, handSet is null ? null : data.AgeGroupReason);
        LoadProperty(WorkedOutAgeGroupProperty, workedOut);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(CanChooseTipContactsProperty, await dal.CanChooseTipContactsAsync(data.CaseId));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [data.PersonId], CaseId: data.CaseId,
            Detail: "case participant"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ICaseParticipantDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] ICaseParticipantDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private CaseParticipantUpdate ToUpdate()
    {
        var group = ReadProperty(AgeGroupProperty);
        var handSet = CanSetAgeGroup && !string.IsNullOrEmpty(group);
        return new CaseParticipantUpdate(ReadProperty(IdProperty), ReadProperty(CaseIdProperty),
            ReadProperty(PersonIdProperty) ?? Guid.Empty, ReadProperty(RoleProperty),
            CaseDates.ToDate(ReadProperty(FromOnProperty)), CaseDates.ToDate(ReadProperty(ToOnProperty)),
            ReadProperty(NotesProperty), ReadProperty(IsTipContactProperty),
            handSet ? group : null, handSet ? ReadProperty(AgeGroupReasonProperty) : null, ReadProperty(VersionProperty));
    }

    /// <summary>Only the lead contact or a Director sets the tip-contact box by hand (CASE-31); checked again on save.</summary>
    private sealed class MayChooseTipContacts : AuthorizationRule
    {
        private readonly Csla.Core.IPropertyInfo _can;

        public MayChooseTipContacts(Csla.Core.IPropertyInfo tipContact, Csla.Core.IPropertyInfo can)
            : base(AuthorizationActions.WriteProperty, tipContact)
        {
            _can = can;
            CacheResult = false;
        }

        protected override void Execute(IAuthorizationContext context)
            => context.HasPermission = context.Target is not null && ReadProperty(context.Target, _can) is true;
    }

    /// <summary>A law-enforcement contact is a tip contact by default (CASE-31); it can be turned off.</summary>
    private sealed class LawEnforcementIsTipContact : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _tipContact;

        public LawEnforcementIsTipContact(Csla.Core.IPropertyInfo role, Csla.Core.IPropertyInfo tipContact)
            : base(role)
        {
            _tipContact = tipContact;
            InputProperties.Add(role);
            AffectedProperties.Add(tipContact);
        }

        protected override void Execute(IRuleContext context)
        {
            // While adding, the box follows the role; after that it is the user's choice.
            if (context.Target is CaseParticipantEdit { IsNew: true }
                && context.InputPropertyValues[PrimaryProperty!] is string { Length: > 0 } role)
                context.AddOutValue(_tipContact, role == ParticipantRoles.LawEnforcement);
        }
    }

    private sealed class HandSetAgeGroup : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _role;
        private readonly Csla.Core.IPropertyInfo _workedOut;

        public HandSetAgeGroup(Csla.Core.IPropertyInfo ageGroup, Csla.Core.IPropertyInfo role, Csla.Core.IPropertyInfo workedOut)
            : base(ageGroup)
        {
            _role = role;
            _workedOut = workedOut;
            InputProperties.Add(ageGroup);
            InputProperties.Add(role);
            InputProperties.Add(workedOut);
        }

        protected override void Execute(IRuleContext context)
        {
            var group = context.InputPropertyValues[PrimaryProperty!] as string;
            if (string.IsNullOrEmpty(group))
                return;
            // For anyone but a subject the value isn't saved (CanSetAgeGroup), so it needs no error
            // on a field the form no longer shows.
            if (group is not (AgeGroups.Adult or AgeGroups.Minor))
                context.AddErrorResult("Choose adult or minor.");
            else if (context.InputPropertyValues[_role] as string == ParticipantRoles.Subject
                     && context.InputPropertyValues[_workedOut] is not null)
                context.AddErrorResult("It's worked out from the birth date, so it isn't set by hand.");
        }
    }

    private sealed class ReasonForAgeGroup : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _group;

        public ReasonForAgeGroup(Csla.Core.IPropertyInfo reason, Csla.Core.IPropertyInfo group)
            : base(reason)
        {
            _group = group;
            InputProperties.Add(reason);
            InputProperties.Add(group);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.Target is CaseParticipantEdit { CanSetAgeGroup: true }
                && !string.IsNullOrEmpty(context.InputPropertyValues[_group] as string)
                && string.IsNullOrWhiteSpace(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Say why it's set by hand (CASE-18).");
        }
    }
}

/// <summary>A date that can't be before another.</summary>
internal sealed class DateNotBefore : BusinessRule
{
    private readonly Csla.Core.IPropertyInfo _earlier;
    private readonly string _message;

    public DateNotBefore(Csla.Core.IPropertyInfo later, Csla.Core.IPropertyInfo earlier, string message)
        : base(later)
    {
        _earlier = earlier;
        _message = message;
        InputProperties.Add(later);
        InputProperties.Add(earlier);
    }

    protected override void Execute(IRuleContext context)
    {
        if (context.InputPropertyValues[PrimaryProperty!] is DateTime later
            && context.InputPropertyValues[_earlier] is DateTime earlier && later.Date < earlier.Date)
            context.AddErrorResult(_message);
    }
}

/// <summary>Takes a person off a case (CASE-4). The change log keeps the row.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RemoveCaseParticipantCommand : CommandBase<RemoveCaseParticipantCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RemoveCaseParticipantCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid participantId, [Inject] ICaseParticipantDal dal)
    {
        await dal.RemoveAsync(caseId, participantId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Adds or changes one of the case's external references (CASE-6).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ExternalReferenceEdit : BusinessBase<ExternalReferenceEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid CaseId { get; private set; }

    [Display(Name = "Kind")]
    public partial string Kind { get; set; }

    [Display(Name = "Agency")]
    public partial string? Agency { get; set; }

    [Display(Name = "Number")]
    public partial string ReferenceNumber { get; set; }

    [Display(Name = "Notes")]
    public partial string? Notes { get; set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(KindProperty) { MessageText = "Choose the kind of reference." });
        BusinessRules.AddRule(new Required(ReferenceNumberProperty) { MessageText = "Give the reference number." });
        BusinessRules.AddRule(new TrimmedMaxLength(ReferenceNumberProperty, 100));
    }

    /// <summary>The length the data layer stores: without spaces around it.</summary>
    private sealed class TrimmedMaxLength : BusinessRule
    {
        private readonly int _max;

        public TrimmedMaxLength(Csla.Core.IPropertyInfo property, int max)
            : base(property)
        {
            _max = max;
            InputProperties.Add(property);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is string text && text.Trim().Length > _max)
                context.AddErrorResult($"At most {_max} characters.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ExternalReferenceEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(ExternalReferenceEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(ExternalReferenceEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Create]
    private async Task Create(Guid caseId)
    {
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(KindProperty, ExternalReferenceKinds.LawEnforcement);
        LoadProperty(AgencyProperty, null);
        LoadProperty(NotesProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid caseId, Guid referenceId, [Inject] ICaseParticipantDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetReferenceAsync(caseId, referenceId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That reference doesn't exist, or you can't see the case.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(AgencyProperty, data.Agency);
        LoadProperty(ReferenceNumberProperty, data.ReferenceNumber);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [data.CaseId], CaseId: data.CaseId,
            Detail: "external reference"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ICaseParticipantDal dal)
    {
        var (id, version) = await dal.AddReferenceAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] ICaseParticipantDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateReferenceAsync(ToUpdate()));

    private ExternalReferenceUpdate ToUpdate() => new(ReadProperty(IdProperty), ReadProperty(CaseIdProperty), ReadProperty(KindProperty),
        ReadProperty(AgencyProperty), ReadProperty(ReferenceNumberProperty), ReadProperty(NotesProperty), ReadProperty(VersionProperty));
}

[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RemoveExternalReferenceCommand : CommandBase<RemoveExternalReferenceCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RemoveExternalReferenceCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid referenceId, [Inject] ICaseParticipantDal dal)
    {
        await dal.RemoveReferenceAsync(caseId, referenceId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>
/// The missing-person profile of one of the case's subjects (CASE-5): one per case, since last
/// seen and the circumstances belong to one disappearance. A second case about the same person
/// starts from the description on an earlier case the user may see.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MissingPersonProfileEdit : BusinessBase<MissingPersonProfileEdit>
{
    public partial Guid CaseId { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial Guid? ProfileId { get; private set; }

    [Display(Name = "Height")]
    public partial string? Height { get; set; }

    [Display(Name = "Weight")]
    public partial string? Weight { get; set; }

    [Display(Name = "Build")]
    public partial string? Build { get; set; }

    [Display(Name = "Hair")]
    public partial string? Hair { get; set; }

    [Display(Name = "Eyes")]
    public partial string? Eyes { get; set; }

    [Display(Name = "Distinguishing features")]
    public partial string? DistinguishingFeatures { get; set; }

    [Display(Name = "Medical and risk notes")]
    public partial string? RiskNotes { get; set; }

    [Display(Name = "Last seen")]
    public partial DateTimeOffset? LastSeenAt { get; set; }

    [Display(Name = "Last seen where")]
    public partial string? LastSeenLocation { get; set; }

    [Display(Name = "Circumstances")]
    public partial string? Circumstances { get; set; }

    /// <summary>Whether the current user may change it (edit access to the case).</summary>
    public partial bool CanEdit { get; private set; }

    /// <summary>Whether the description was copied from their profile on an earlier case (not saved here yet).</summary>
    public partial bool FromEarlierCase { get; private set; }

    /// <summary>Keeps the copied description as it is, so it can be saved for this case unchanged.</summary>
    public void KeepEarlierDescription()
    {
        if (FromEarlierCase)
            MarkDirty();
    }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NotInFuture(LastSeenAtProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(MissingPersonProfileEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(MissingPersonProfileEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Fetch]
    private async Task Fetch(Guid caseId, Guid personId, [Inject] ICaseParticipantDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetProfileAsync(caseId, personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That isn't a subject of a case you can see.");
        }
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(ProfileIdProperty, data.Id);
        LoadProperty(HeightProperty, data.Height);
        LoadProperty(WeightProperty, data.Weight);
        LoadProperty(BuildProperty, data.Build);
        LoadProperty(HairProperty, data.Hair);
        LoadProperty(EyesProperty, data.Eyes);
        LoadProperty(DistinguishingFeaturesProperty, data.DistinguishingFeatures);
        LoadProperty(RiskNotesProperty, data.RiskNotes);
        LoadProperty(LastSeenAtProperty, data.LastSeenAt);
        LoadProperty(LastSeenLocationProperty, data.LastSeenLocation);
        LoadProperty(CircumstancesProperty, data.Circumstances);
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(FromEarlierCaseProperty, data.FromEarlierCase);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [data.PersonId], CaseId: caseId,
            Detail: "missing-person profile"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ICaseParticipantDal dal)
    {
        var (id, version) = await dal.SaveProfileAsync(new MissingPersonProfileUpdate(ReadProperty(CaseIdProperty), ReadProperty(PersonIdProperty),
            ReadProperty(HeightProperty), ReadProperty(WeightProperty), ReadProperty(BuildProperty), ReadProperty(HairProperty),
            ReadProperty(EyesProperty), ReadProperty(DistinguishingFeaturesProperty), ReadProperty(RiskNotesProperty),
            ReadProperty(LastSeenAtProperty), ReadProperty(LastSeenLocationProperty), ReadProperty(CircumstancesProperty),
            ReadProperty(ProfileIdProperty) is null ? null : ReadProperty(VersionProperty)));
        LoadProperty(ProfileIdProperty, id);
        LoadProperty(FromEarlierCaseProperty, false);
        LoadProperty(VersionProperty, version);
    }

    private sealed class NotInFuture : BusinessRule
    {
        public NotInFuture(Csla.Core.IPropertyInfo property)
            : base(property)
        {
            InputProperties.Add(property);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTimeOffset at && at > DateTimeOffset.UtcNow.AddMinutes(5))
                context.AddErrorResult("The last-seen time can't be in the future.");
        }
    }
}

/// <summary>A case a person takes part in, as their page lists it (HOME-1).</summary>
[CslaImplementProperties]
public partial class PersonCaseInfo : ReadOnlyBase<PersonCaseInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }
    public partial string Status { get; private set; }
    public partial string Roles { get; private set; }
    public partial string? LeadName { get; private set; }

    [FetchChild]
    private void FetchChild(PersonCaseData data)
    {
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(RolesProperty, string.Join(", ", data.Role.Split(',').Select(ParticipantRoles.DisplayName)));
        LoadProperty(LeadNameProperty, data.LeadName);
    }
}

public partial class PersonCaseList : ReadOnlyListBase<PersonCaseList, PersonCaseInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonCaseData> rows, [Inject] IChildDataPortal<PersonCaseInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// The cases a person takes part in that the user may see, and a count of the others, shown
/// without anything about them (HOME-3). Empty for MCM's own people (TEAM-9) and the user's own
/// record (TEAM-11), checked in SQL.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonCases : ReadOnlyBase<PersonCases>
{
    public partial PersonCaseList Cases { get; private set; }

    /// <summary>Cases the person is part of that the user may not see.</summary>
    public partial int OtherCount { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PersonCases), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] ICaseParticipantDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonCaseList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListForPersonAsync(personId);
        LoadProperty(CasesProperty, await listPortal.FetchChildAsync(data.Visible));
        LoadProperty(OtherCountProperty, data.OtherCount);
        if (data.Visible.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [.. data.Visible.Select(c => c.CaseId)],
                Detail: "person's cases"));
        await session.CommitAsync();
    }
}