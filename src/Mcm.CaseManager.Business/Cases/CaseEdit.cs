using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>
/// The case record (CASE-3): number, status, categories, key dates, who is assigned (lead first)
/// and the status history. Only those assigned and Directors can open it (CASE-8), checked in
/// SQL; only those with edit access can change the key dates.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseEdit : BusinessBase<CaseEdit>
{
    public partial Guid Id { get; private set; }
    public partial string Number { get; private set; }
    public partial string Status { get; private set; }
    public partial DateTime OpenedAt { get; private set; }
    public partial DateTime? ClosedAt { get; private set; }
    public partial string OpeningCategory { get; private set; }
    public partial string CurrentCategory { get; private set; }
    public partial string? ClosingCategory { get; private set; }
    public partial string? ClosureReason { get; private set; }
    public partial Guid? InquiryId { get; private set; }
    public partial string? InquiryNumber { get; private set; }

    [Display(Name = "Missing since")]
    public partial DateTime? MissingSince { get; set; }

    [Display(Name = "Reported to police on")]
    public partial DateTime? ReportedOn { get; set; }

    [Display(Name = "Located on")]
    public partial DateTime? LocatedOn { get; set; }

    /// <summary>Whether the current user may change the case (Director or an edit assignment).</summary>
    public partial bool CanEdit { get; private set; }

    /// <summary>Whether the current user is a Director, who manages the assignments.</summary>
    public partial bool IsDirector { get; private set; }

    /// <summary>HIST-1: entered from MCM's paper files, with their dates.</summary>
    public partial bool BackEntered { get; private set; }

    public partial long Version { get; private set; }

    public partial CaseAssignmentList Assignments { get; private set; }
    public partial CaseStatusHistoryList StatusHistory { get; private set; }
    public partial CaseParticipantList Participants { get; private set; }
    public partial ExternalReferenceList References { get; private set; }
    public partial Guid CurrentCategoryId { get; private set; }
    public partial CaseTagList Tags { get; private set; }
    public partial CategoryChangeList CategoryChanges { get; private set; }
    public partial ClosureRequestList ClosureRequests { get; private set; }

    /// <summary>Whether closing needs a Director's approval (the setting, CASE-7).</summary>
    public partial bool ClosureNeedsApproval { get; private set; }

    /// <summary>Whether the user may decide closure requests and close the case directly: a Director who manages it.</summary>
    public partial bool CanDecideClosure { get; private set; }

    public partial bool CanReopen { get; private set; }

    /// <summary>The signed consent forms (PER-9), current first.</summary>
    public partial ConsentList Consents { get; private set; }

    /// <summary>Publicity about the case (CASE-19), running first.</summary>
    public partial PublicityList Publicity { get; private set; }

    /// <summary>A current signed consent form is on file (CASE-28).</summary>
    public partial bool HasCurrentConsent { get; private set; }

    /// <summary>An adult subject has no current form of their own on file (CASE-21).</summary>
    public partial bool AdultNeedsConsent { get; private set; }

    /// <summary>The services no current form covers, by name, separated by commas (CASE-28); empty when all are covered.</summary>
    public partial string ServicesWithoutConsent { get; private set; }

    public bool IsOpen => Status == "open";


    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new DateOrder(ReportedOnProperty, MissingSinceProperty, "The report date can't be before the missing-since date."));
        BusinessRules.AddRule(new DateOrder(LocatedOnProperty, MissingSinceProperty, "The located date can't be before the missing-since date."));
        BusinessRules.AddRule(new Dependency(MissingSinceProperty, ReportedOnProperty, LocatedOnProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(CaseEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(CaseEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] ICaseDal dal, [Inject] ICaseParticipantDal participantDal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<CaseAssignmentList> assignmentsPortal,
        [Inject] IChildDataPortal<CaseStatusHistoryList> historyPortal, [Inject] IChildDataPortal<CaseParticipantList> participantsPortal,
        [Inject] IChildDataPortal<ExternalReferenceList> referencesPortal, [Inject] ICaseStatusDal statusDal,
        [Inject] IChildDataPortal<CaseTagList> tagsPortal, [Inject] IChildDataPortal<CategoryChangeList> changesPortal,
        [Inject] IChildDataPortal<ClosureRequestList> requestsPortal, [Inject] IConsentDal consentDal,
        [Inject] IChildDataPortal<ConsentList> consentsPortal, [Inject] IPublicityDal publicityDal,
        [Inject] IChildDataPortal<PublicityList> publicityPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            // AUD-9: a refused attempt is recorded too.
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [id], CaseId: id));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        }
        Load(data);
        LoadProperty(AssignmentsProperty, await assignmentsPortal.FetchChildAsync(data.Assignments));
        LoadProperty(StatusHistoryProperty, await historyPortal.FetchChildAsync(data.StatusHistory));
        var participants = await participantDal.ListAsync(id);
        LoadProperty(ParticipantsProperty, await participantsPortal.FetchChildAsync(participants));
        LoadProperty(ReferencesProperty, await referencesPortal.FetchChildAsync(await participantDal.ListReferencesAsync(id)));
        var status = await statusDal.GetAsync(id) ?? throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        LoadProperty(TagsProperty, await tagsPortal.FetchChildAsync(status.Tags));
        LoadProperty(CategoryChangesProperty, await changesPortal.FetchChildAsync(status.CategoryChanges));
        LoadProperty(ClosureRequestsProperty, await requestsPortal.FetchChildAsync(status.ClosureRequests));
        LoadProperty(ClosureNeedsApprovalProperty, status.ClosureNeedsApproval);
        LoadProperty(CanDecideClosureProperty, status.CanDecide);
        LoadProperty(CanReopenProperty, status.CanReopen);
        var consents = await consentDal.ListAsync(id) ?? throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        LoadProperty(ConsentsProperty, await consentsPortal.FetchChildAsync(consents.Consents));
        LoadProperty(HasCurrentConsentProperty, consents.HasCurrent);
        LoadProperty(AdultNeedsConsentProperty, consents.AdultNeedsConsent);
        LoadProperty(ServicesWithoutConsentProperty, string.Join(", ", consents.ServicesWithoutConsent));
        var publicity = await publicityDal.ListAsync(id) ?? throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        LoadProperty(PublicityProperty, await publicityPortal.FetchChildAsync(publicity));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [id], CaseId: id));
        // The participants' names show too: it shows in each person's access report.
        if (participants.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person",
                RecordIds: [.. participants.Select(p => p.PersonId).Distinct()], CaseId: id, Detail: "case participants"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ICaseDal dal)
    {
        var version = await dal.UpdateAsync(new CaseUpdateData(ReadProperty(IdProperty), ReadProperty(VersionProperty),
            CaseDates.ToDate(ReadProperty(MissingSinceProperty)), CaseDates.ToDate(ReadProperty(ReportedOnProperty)),
            CaseDates.ToDate(ReadProperty(LocatedOnProperty))));
        LoadProperty(VersionProperty, version);
    }

    private void Load(CaseDetailData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(OpenedAtProperty, data.OpenedAt);
        LoadProperty(ClosedAtProperty, data.ClosedAt);
        LoadProperty(OpeningCategoryProperty, data.OpeningCategory);
        LoadProperty(CurrentCategoryProperty, data.CurrentCategory);
        LoadProperty(CurrentCategoryIdProperty, data.CurrentCategoryId);
        LoadProperty(ClosingCategoryProperty, data.ClosingCategory);
        LoadProperty(ClosureReasonProperty, data.ClosureReason);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(InquiryNumberProperty, data.InquiryNumber);
        LoadProperty(MissingSinceProperty, CaseDates.ToDateTime(data.MissingSince));
        LoadProperty(ReportedOnProperty, CaseDates.ToDateTime(data.ReportedOn));
        LoadProperty(LocatedOnProperty, CaseDates.ToDateTime(data.LocatedOn));
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(IsDirectorProperty, data.IsDirector);
        LoadProperty(BackEnteredProperty, data.BackEntered);
        LoadProperty(VersionProperty, data.Version);
    }

    private sealed class DateOrder : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _earlier;
        private readonly string _message;

        public DateOrder(Csla.Core.IPropertyInfo later, Csla.Core.IPropertyInfo earlier, string message)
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
}

/// <summary>Key dates are calendar dates: kept as DateOnly in the data layer, DateTime (date part only) for the date pickers.</summary>
public static class CaseDates
{
    public static DateOnly? ToDate(DateTime? value) => value is { } d ? DateOnly.FromDateTime(d) : null;

    public static DateTime? ToDateTime(DateOnly? value) => value?.ToDateTime(TimeOnly.MinValue);
}

/// <summary>Someone assigned to a case, now or before (CASE-8, CASE-26).</summary>
[CslaImplementProperties]
public partial class CaseAssignmentInfo : ReadOnlyBase<CaseAssignmentInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid UserId { get; private set; }
    public partial string UserName { get; private set; }
    public partial string Access { get; private set; }
    public partial bool IsLead { get; private set; }
    public partial DateTime AssignedAt { get; private set; }
    public partial string? AssignedBy { get; private set; }
    public partial DateTime? EndedAt { get; private set; }

    public bool IsActive => EndedAt is null;

    public bool CanEdit => Access == CaseAccess.Edit;

    [FetchChild]
    private void FetchChild(CaseAssignmentData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(UserNameProperty, data.UserName);
        LoadProperty(AccessProperty, data.Access);
        LoadProperty(IsLeadProperty, data.IsLead);
        LoadProperty(AssignedAtProperty, data.AssignedAt);
        LoadProperty(AssignedByProperty, data.AssignedBy);
        LoadProperty(EndedAtProperty, data.EndedAt);
    }
}

public partial class CaseAssignmentList : ReadOnlyListBase<CaseAssignmentList, CaseAssignmentInfo>
{
    public CaseAssignmentInfo? Lead => this.FirstOrDefault(a => a.IsLead && a.IsActive);

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CaseAssignmentData> rows, [Inject] IChildDataPortal<CaseAssignmentInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One status change (CASE-7).</summary>
[CslaImplementProperties]
public partial class CaseStatusChangeInfo : ReadOnlyBase<CaseStatusChangeInfo>
{
    public partial string? FromStatus { get; private set; }
    public partial string ToStatus { get; private set; }
    public partial string? Reason { get; private set; }
    public partial DateTime ChangedAt { get; private set; }
    public partial string? ChangedBy { get; private set; }

    [FetchChild]
    private void FetchChild(CaseStatusChangeData data)
    {
        LoadProperty(FromStatusProperty, data.FromStatus);
        LoadProperty(ToStatusProperty, data.ToStatus);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(ChangedAtProperty, data.ChangedAt);
        LoadProperty(ChangedByProperty, data.ChangedBy);
    }
}

public partial class CaseStatusHistoryList : ReadOnlyListBase<CaseStatusHistoryList, CaseStatusChangeInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CaseStatusChangeData> rows, [Inject] IChildDataPortal<CaseStatusChangeInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
