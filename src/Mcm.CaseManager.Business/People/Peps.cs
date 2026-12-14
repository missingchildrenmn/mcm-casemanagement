using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// Previously encountered persons (PEP-1, PEP-2, PEP-6, PEP-9, PEP-10). Who sees what is decided
// in SQL (mcm.can_see_pep_flag, mcm.can_see_pep_file); these classes only carry it.

/// <summary>A case the user can see that the person is linked to (to ask the Directors about them).</summary>
[CslaImplementProperties]
public partial class PepCaseChoiceInfo : ReadOnlyBase<PepCaseChoiceInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }

    [FetchChild]
    private void FetchChild(PepCaseChoice data)
    {
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(NumberProperty, data.Number);
    }
}

public partial class PepCaseChoiceList : ReadOnlyListBase<PepCaseChoiceList, PepCaseChoiceInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepCaseChoice> rows, [Inject] IChildDataPortal<PepCaseChoiceInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>What the user may know and do about a person's designation, for the person page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepStatus : ReadOnlyBase<PepStatus>
{
    /// <summary>Designated, as far as this user may be told (PEP-6, PEP-10).</summary>
    public partial bool IsPep { get; private set; }

    public partial bool CanSeeFile { get; private set; }
    public partial bool CanDesignate { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    /// <summary>Cases to name when asking the Directors to designate the person (PEP-1).</summary>
    public partial PepCaseChoiceList RequestCases { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepStatus), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPepDal dal, [Inject] IChildDataPortal<PepCaseChoiceList> listPortal)
    {
        var data = await dal.GetStatusAsync(personId)
            ?? throw new RecordNotFoundException("That person doesn't exist, or you can't see them.");
        LoadProperty(IsPepProperty, data.IsPep);
        LoadProperty(CanSeeFileProperty, data.CanSeeFile);
        LoadProperty(CanDesignateProperty, data.CanDesignate);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
        LoadProperty(RequestCasesProperty, await listPortal.FetchChildAsync(data.RequestCases));
    }
}

/// <summary>One designation, open or closed.</summary>
[CslaImplementProperties]
public partial class PepDesignationInfo : ReadOnlyBase<PepDesignationInfo>
{
    public partial DateTime DesignatedAt { get; private set; }
    public partial string? DesignatedBy { get; private set; }

    /// <summary>Directors only.</summary>
    public partial string? Reason { get; private set; }

    public partial DateTime? ClosedAt { get; private set; }
    public partial string? ClosedBy { get; private set; }

    /// <summary>Directors only.</summary>
    public partial string? CloseReason { get; private set; }

    [FetchChild]
    private void FetchChild(PepDesignationData data)
    {
        LoadProperty(DesignatedAtProperty, data.DesignatedAt.UtcDateTime);
        LoadProperty(DesignatedByProperty, data.DesignatedBy);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(ClosedAtProperty, data.ClosedAt?.UtcDateTime);
        LoadProperty(ClosedByProperty, data.ClosedBy);
        LoadProperty(CloseReasonProperty, data.CloseReason);
    }
}

public partial class PepDesignationList : ReadOnlyListBase<PepDesignationList, PepDesignationInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepDesignationData> rows, [Inject] IChildDataPortal<PepDesignationInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A case on the file: number, category, status, dates and lead only (PEP-6, PEP-8).</summary>
[CslaImplementProperties]
public partial class PepCaseInfo : ReadOnlyBase<PepCaseInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }
    public partial string? Category { get; private set; }
    public partial bool IsOpen { get; private set; }
    public partial string? Lead { get; private set; }

    /// <summary>The person's parts in the case, as stored (participant roles, or "tip").</summary>
    public partial string Roles { get; private set; }

    /// <summary>Whether the user may open the case.</summary>
    public partial bool CanOpen { get; private set; }

    public partial DateTime OpenedAt { get; private set; }
    public partial DateTime? ClosedAt { get; private set; }

    [FetchChild]
    private void FetchChild(PepCaseData data)
    {
        LoadProperty(OpenedAtProperty, data.OpenedAt.UtcDateTime);
        LoadProperty(ClosedAtProperty, data.ClosedAt?.UtcDateTime);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(CategoryProperty, data.Category);
        LoadProperty(IsOpenProperty, data.IsOpen);
        LoadProperty(LeadProperty, data.Lead);
        LoadProperty(RolesProperty, data.Roles);
        LoadProperty(CanOpenProperty, data.CanOpen);
    }
}

public partial class PepCaseList : ReadOnlyListBase<PepCaseList, PepCaseInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepCaseData> rows, [Inject] IChildDataPortal<PepCaseInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A linked case closed or reopened (PEP-8): when only.</summary>
[CslaImplementProperties]
public partial class PepCaseStatusInfo : ReadOnlyBase<PepCaseStatusInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial DateTime ChangedAt { get; private set; }
    public partial bool Closed { get; private set; }

    [FetchChild]
    private void FetchChild(PepCaseStatusData data)
    {
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(ChangedAtProperty, data.ChangedAt.UtcDateTime);
        LoadProperty(ClosedProperty, data.Closed);
    }
}

public partial class PepCaseStatusList : ReadOnlyListBase<PepCaseStatusList, PepCaseStatusInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepCaseStatusData> rows, [Inject] IChildDataPortal<PepCaseStatusInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>An inquiry or tip on the file.</summary>
[CslaImplementProperties]
public partial class PepInquiryInfo : ReadOnlyBase<PepInquiryInfo>
{
    public partial Guid InquiryId { get; private set; }
    public partial string Number { get; private set; }
    public partial string Type { get; private set; }
    public partial DateTime ReceivedAt { get; private set; }

    /// <summary>caller, subject, or both.</summary>
    public partial string Role { get; private set; }

    [FetchChild]
    private void FetchChild(PepInquiryData data)
    {
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(TypeProperty, data.Type);
        LoadProperty(ReceivedAtProperty, data.ReceivedAt.UtcDateTime);
        LoadProperty(RoleProperty, data.Role);
    }
}

public partial class PepInquiryList : ReadOnlyListBase<PepInquiryList, PepInquiryInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepInquiryData> rows, [Inject] IChildDataPortal<PepInquiryInfo> childPortal)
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
/// The PEP file (PEP-2, PEP-6): everything the person is linked to. Directors see all of it;
/// case workers assigned to a linked case see the shared part. Every view is logged (PEP-9).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepFile : ReadOnlyBase<PepFile>
{
    public partial Guid PersonId { get; private set; }
    public partial string Name { get; private set; }

    /// <summary>The Directors' view.</summary>
    public partial bool Full { get; private set; }

    /// <summary>The designation is open.</summary>
    public partial bool IsOpen { get; private set; }

    public partial PepDesignationList Designations { get; private set; }
    public partial PepCaseList Cases { get; private set; }
    public partial PepInquiryList Inquiries { get; private set; }

    /// <summary>Closings and reopenings of the linked cases, for the timeline (PEP-8).</summary>
    public partial PepCaseStatusList CaseStatusChanges { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepFile), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPepDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepDesignationList> designationsPortal, [Inject] IChildDataPortal<PepCaseList> casesPortal,
        [Inject] IChildDataPortal<PepInquiryList> inquiriesPortal, [Inject] IChildDataPortal<PepCaseStatusList> statusPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetFileAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "pep file"));
            await session.CommitAsync();
            throw new RecordNotFoundException("There is no file for this person that you can see.");
        }
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(FullProperty, data.Full);
        LoadProperty(IsOpenProperty, data.IsOpen);
        LoadProperty(DesignationsProperty, await designationsPortal.FetchChildAsync(data.Designations));
        LoadProperty(CasesProperty, await casesPortal.FetchChildAsync(data.Cases));
        LoadProperty(InquiriesProperty, await inquiriesPortal.FetchChildAsync(data.Inquiries));
        LoadProperty(CaseStatusChangesProperty, await statusPortal.FetchChildAsync(data.CaseStatusChanges));
        // PEP-9: the view is logged against the person, so it shows in their access report.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId], Detail: "pep file"));
        var lookedUp = data.Cases.Where(c => !c.CanOpen).Select(c => c.CaseId).ToArray();
        if (lookedUp.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case", RecordIds: lookedUp, Detail: "pep file"));
        await session.CommitAsync();
    }
}

/// <summary>A file on the list of PEPs (PEP-8): the name, the designation and counts only.</summary>
[CslaImplementProperties]
public partial class PepListInfo : ReadOnlyBase<PepListInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string Name { get; private set; }
    public partial bool IsOpen { get; private set; }
    public partial DateTime DesignatedAt { get; private set; }
    public partial int Cases { get; private set; }
    public partial int Records { get; private set; }
    public partial int Inquiries { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    [FetchChild]
    private void FetchChild(PepListData data)
    {
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(IsOpenProperty, data.IsOpen);
        LoadProperty(DesignatedAtProperty, data.DesignatedAt.UtcDateTime);
        LoadProperty(CasesProperty, data.Cases);
        LoadProperty(RecordsProperty, data.Records);
        LoadProperty(InquiriesProperty, data.Inquiries);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
    }
}

/// <summary>
/// PEP-8: the PEP files the user may open, with counts of linked cases, outside records and
/// inquiries. Directors see every file; case workers those on a case they're assigned to.
/// Logged as a search naming every person listed (PEP-9).
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepList : ReadOnlyListBase<PepList, PepListInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));

    [Fetch]
    private async Task Fetch([Inject] IPepDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepListInfo> childPortal)
    {
        // One session, so the read and its log share a request id.
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListFilesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "person",
            RecordIds: [.. rows.Select(r => r.PersonId)], Detail: "pep list"));
        await session.CommitAsync();
    }
}

/// <summary>A Director designates a person as a PEP, or closes the designation (PEP-1).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepDesignationCommand : CommandBase<PepDesignationCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepDesignationCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Designates the person when <paramref name="designate"/>, otherwise closes the designation.</summary>
    [Execute]
    private async Task Execute(Guid personId, bool designate, string reason, [Inject] IPepDal dal)
    {
        if (designate)
            await dal.DesignateAsync(personId, reason);
        else
            await dal.CloseAsync(personId, reason);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Asks the Directors to designate someone linked to a case the user can see (PEP-1).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepRequestCommand : CommandBase<PepRequestCommand>
{
    public partial Guid RequestId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepRequestCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));

    [Execute]
    private async Task Execute(Guid personId, Guid caseId, string note, [Inject] IPepDal dal)
        => LoadProperty(RequestIdProperty, await dal.RequestAsync(personId, caseId, note));
}
