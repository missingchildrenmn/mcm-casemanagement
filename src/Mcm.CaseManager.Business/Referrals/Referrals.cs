using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Referrals;

/// <summary>
/// A referral from a case or an inquiry to an organization (REF-1): seen and changed with its
/// case or inquiry, never deleted. A status change is kept in the history with the note given.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ReferralEdit : BusinessBase<ReferralEdit>
{
    public partial Guid Id { get; private set; }

    public partial Guid? CaseId { get; private set; }

    public partial Guid? InquiryId { get; private set; }

    /// <summary>The case's or inquiry's number, for display.</summary>
    public partial string? ParentNumber { get; private set; }

    /// <summary>As a Guid string.</summary>
    [Display(Name = "Referred to")]
    public partial string? OrganizationId { get; set; }

    /// <summary>The saved organization's name, shown even after it is retired.</summary>
    public partial string? OrganizationName { get; private set; }

    /// <summary>The professional spoken to there, as a Guid string; optional (PRO-2).</summary>
    [Display(Name = "Contact there")]
    public partial string? ContactPersonId { get; set; }

    /// <summary>The saved contact's name, shown even if they are no longer connected to the organization.</summary>
    public partial string? ContactName { get; private set; }

    [Display(Name = "Date referred")]
    public partial DateTime? ReferredOn { get; set; }

    [Display(Name = "Reason")]
    [StringLength(4000)]
    public partial string? Reason { get; set; }

    [Display(Name = "Status")]
    public partial string Status { get; set; }

    [Display(Name = "Outcome")]
    [StringLength(4000)]
    public partial string? Outcome { get; set; }

    /// <summary>Kept with a status change in the history; not part of the referral itself.</summary>
    [Display(Name = "Note on the status change")]
    [StringLength(1000)]
    public partial string? StatusNote { get; set; }

    /// <summary>The status when opened, to tell a status change.</summary>
    public partial string SavedStatus { get; private set; }

    public partial string? RecordedByName { get; private set; }

    /// <summary>The user may change the referral: they may edit its case or inquiry.</summary>
    public partial bool CanEdit { get; private set; }

    public partial long Version { get; private set; }

    public partial ConnectionChoiceList Organizations { get; private set; }

    public partial ReferralStatusList History { get; private set; }

    public bool StatusChanged => !IsNew && Status != SavedStatus;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new PersonOrganizationEdit.GuidChoiceRule(OrganizationIdProperty, required: true, "Choose the organization."));
        BusinessRules.AddRule(new PersonOrganizationEdit.GuidChoiceRule(ContactPersonIdProperty, required: false, "Choose the contact from the list."));
        BusinessRules.AddRule(new Required(ReferredOnProperty) { MessageText = "Give the date of the referral." });
        BusinessRules.AddRule(new NotAfterTodayRule(ReferredOnProperty, "A referral can't be dated in the future."));
        BusinessRules.AddRule(new OneOfRule(StatusProperty, ReferralStatuses.All, allowEmpty: false, "Choose the status."));
    }

    /// <summary>A date no later than today in Minnesota.</summary>
    private sealed class NotAfterTodayRule : BusinessRule
    {
        private readonly string _message;

        public NotAfterTodayRule(Csla.Core.IPropertyInfo primary, string message)
            : base(primary)
        {
            _message = message;
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime d
                && DateOnly.FromDateTime(d) > McmTime.LocalDate(DateTimeOffset.UtcNow))
                context.AddErrorResult(_message);
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ReferralEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ReferralEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ReferralEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    /// <summary>A new referral from a case or inquiry the user may edit; checked again on save.</summary>
    [Create]
    private async Task Create(string kind, Guid id, [Inject] IReferralDal dal, [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal,
        [Inject] IChildDataPortal<ReferralStatusList> historyPortal, [Inject] IAuditDal audit)
    {
        var record = kind switch
        {
            RecordRef.Case or RecordRef.Inquiry => new RecordRef(kind, id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var parent = await dal.GetParentAsync(record);
        if (parent is not { CanEdit: true })
            throw new RecordNotFoundException("That record doesn't exist, or you can't add referrals to it.");
        // The new-referral screen shows the case's or inquiry's number.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: record.Kind, RecordIds: [record.Id],
            CaseId: record.CaseId, Detail: "new referral"));
        LoadProperty(CaseIdProperty, record.CaseId);
        LoadProperty(InquiryIdProperty, record.InquiryId);
        LoadProperty(ParentNumberProperty, parent.Value.Number);
        LoadProperty(OrganizationIdProperty, null);
        LoadProperty(ContactPersonIdProperty, null);
        LoadProperty(ReferredOnProperty, McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue));
        LoadProperty(ReasonProperty, null);
        LoadProperty(StatusProperty, ReferralStatuses.Sent);
        LoadProperty(SavedStatusProperty, ReferralStatuses.Sent);
        LoadProperty(OutcomeProperty, null);
        LoadProperty(StatusNoteProperty, null);
        LoadProperty(CanEditProperty, true);
        LoadProperty(OrganizationsProperty, await choicePortal.FetchChildAsync(await dal.ListOrganizationChoicesAsync(null)));
        LoadProperty(HistoryProperty, await historyPortal.FetchChildAsync((IReadOnlyList<ReferralStatusData>)[]));
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IReferralDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal, [Inject] IChildDataPortal<ReferralStatusList> historyPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "referral", RecordIds: [id], Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This referral doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(ParentNumberProperty, data.ParentNumber);
        LoadProperty(OrganizationIdProperty, data.OrganizationId.ToString());
        LoadProperty(OrganizationNameProperty, data.OrganizationName);
        LoadProperty(ContactPersonIdProperty, data.ContactPersonId?.ToString());
        LoadProperty(ContactNameProperty, data.ContactName);
        LoadProperty(ReferredOnProperty, data.ReferredOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(SavedStatusProperty, data.Status);
        LoadProperty(OutcomeProperty, data.Outcome);
        LoadProperty(StatusNoteProperty, null);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(OrganizationsProperty, await choicePortal.FetchChildAsync(await dal.ListOrganizationChoicesAsync(id)));
        LoadProperty(HistoryProperty, await historyPortal.FetchChildAsync(data.History));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "referral", RecordIds: [id], CaseId: data.CaseId));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IReferralDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
        LoadProperty(SavedStatusProperty, ReadProperty(StatusProperty));
    }

    [Update]
    private async Task Update([Inject] IReferralDal dal)
    {
        LoadProperty(VersionProperty, await dal.UpdateAsync(ToData(), HelpRequestEdit.Clean(ReadProperty(StatusNoteProperty))));
        LoadProperty(SavedStatusProperty, ReadProperty(StatusProperty));
        LoadProperty(StatusNoteProperty, null);
    }

    private ReferralData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(CaseIdProperty), ReadProperty(InquiryIdProperty), null,
        Guid.TryParse(ReadProperty(OrganizationIdProperty), out var organization) ? organization : Guid.Empty, null,
        Guid.TryParse(ReadProperty(ContactPersonIdProperty), out var contact) ? contact : null, null,
        DateOnly.FromDateTime(ReadProperty(ReferredOnProperty) ?? DateTime.MinValue),
        HelpRequestEdit.Clean(ReadProperty(ReasonProperty)), ReadProperty(StatusProperty), HelpRequestEdit.Clean(ReadProperty(OutcomeProperty)),
        null, false, ReadProperty(VersionProperty), []);
}

/// <summary>One status change of a referral.</summary>
[CslaImplementProperties]
public partial class ReferralStatusInfo : ReadOnlyBase<ReferralStatusInfo>
{
    public partial string? FromStatus { get; private set; }
    public partial string ToStatus { get; private set; }
    public partial string? Note { get; private set; }
    public partial DateTimeOffset ChangedAt { get; private set; }
    public partial string? ChangedBy { get; private set; }

    [FetchChild]
    private void FetchChild(ReferralStatusData data)
    {
        LoadProperty(FromStatusProperty, data.FromStatus);
        LoadProperty(ToStatusProperty, data.ToStatus);
        LoadProperty(NoteProperty, data.Note);
        LoadProperty(ChangedAtProperty, data.ChangedAt);
        LoadProperty(ChangedByProperty, data.ChangedBy);
    }
}

/// <summary>A referral's status history, oldest first.</summary>
public partial class ReferralStatusList : ReadOnlyListBase<ReferralStatusList, ReferralStatusInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ReferralStatusData> rows, [Inject] IChildDataPortal<ReferralStatusInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One referral in a case's or inquiry's list.</summary>
[CslaImplementProperties]
public partial class ReferralInfo : ReadOnlyBase<ReferralInfo>
{
    public partial Guid Id { get; private set; }
    public partial string? OrganizationName { get; private set; }
    public partial string? ContactName { get; private set; }
    public partial DateTime ReferredOn { get; private set; }
    public partial string? Reason { get; private set; }
    public partial string Status { get; private set; }
    public partial string? Outcome { get; private set; }

    [FetchChild]
    private void FetchChild(ReferralData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(OrganizationNameProperty, data.OrganizationName);
        LoadProperty(ContactNameProperty, data.ContactName);
        LoadProperty(ReferredOnProperty, data.ReferredOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(OutcomeProperty, data.Outcome);
    }
}

/// <summary>The referrals on a case or inquiry (REF-1), newest first.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ReferralList : ReadOnlyListBase<ReferralList, ReferralInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ReferralList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        string kind,
        Guid id,
        [Inject] IReferralDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ReferralInfo> childPortal)
    {
        var record = kind switch
        {
            RecordRef.Case or RecordRef.Inquiry => new RecordRef(kind, id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await using var session = await sessions.BeginAsync();
        var parent = await dal.GetParentAsync(record);
        var rows = parent is null ? null : await dal.ListAsync(record);
        if (parent is null || rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: kind, RecordIds: [id], CaseId: record.CaseId,
                Detail: "referrals"));
            await session.CommitAsync();
            throw new RecordNotFoundException("That record doesn't exist, or you can't see it.");
        }

        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.View, RecordType: "referral", RecordIds: [.. rows.Select(r => r.Id)], CaseId: record.CaseId));
        await session.CommitAsync();
    }
}

/// <summary>
/// The professionals at an organization, as contact choices for a referral; and the referral's
/// own contact if they are no longer connected to it.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ReferralContactList : ReadOnlyListBase<ReferralContactList, LookupInfo>
{
    public IReadOnlyList<(string Value, string Display)> Choices => [.. this.Select(x => (x.Id.ToString(), x.Name))];

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ReferralContactList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <param name="referralId">The referral being changed, or <see cref="Guid.Empty"/> for a new one.</param>
    [Fetch]
    private async Task Fetch(Guid organizationId, Guid referralId, [Inject] IReferralDal dal, [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = await dal.ListContactChoicesAsync(organizationId, referralId == Guid.Empty ? null : referralId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
