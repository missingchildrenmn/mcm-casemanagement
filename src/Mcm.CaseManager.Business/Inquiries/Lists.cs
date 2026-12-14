using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>One inquiry in a list.</summary>
[CslaImplementProperties]
public partial class InquiryInfo : ReadOnlyBase<InquiryInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Number { get; private set; }
    public partial DateTimeOffset ReceivedAt { get; private set; }
    public partial string TypeName { get; private set; }
    public partial string? TypeCode { get; private set; }
    public partial string Status { get; private set; }
    public partial string? CallerName { get; private set; }
    public partial string? AboutName { get; private set; }
    public partial string? Priority { get; private set; }
    public partial string? Disposition { get; private set; }
    public partial bool SourceProtected { get; private set; }

    /// <summary>TIP-2: the caller is a protected source this user may not see (the name is null).</summary>
    public partial bool SourceHidden { get; private set; }

    /// <summary>In a person's history: whether they were the caller or the subject.</summary>
    public partial string? PersonRole { get; private set; }

    [FetchChild]
    private void FetchChild(InquiryListItemData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(ReceivedAtProperty, data.ReceivedAt);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(TypeCodeProperty, data.TypeCode);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(CallerNameProperty, data.CallerName);
        LoadProperty(AboutNameProperty, data.AboutName);
        LoadProperty(PriorityProperty, data.Priority);
        LoadProperty(DispositionProperty, data.Disposition);
        LoadProperty(SourceProtectedProperty, data.SourceProtected);
        LoadProperty(PersonRoleProperty, data.PersonRole);
        LoadProperty(SourceHiddenProperty, data.SourceHidden);
    }
}

/// <summary>
/// Inquiry lists: review lists for the intake team (INQ-10), "my open inquiries" (HOME-2), a
/// person's inquiries (HOME-1) and the most recent. Filtered in SQL by who may see each
/// inquiry, and access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class InquiryList : ReadOnlyListBase<InquiryList, InquiryInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(InquiryList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <param name="kind">Which list.</param>
    /// <param name="personId">For <see cref="InquiryListKind.ForPerson"/>; otherwise <see cref="Guid.Empty"/>.</param>
    [Fetch]
    private async Task Fetch(
        InquiryListKind kind,
        Guid personId,
        [Inject] IInquiryDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<InquiryInfo> childPortal)
    {
        if (kind == InquiryListKind.ForPerson && personId == Guid.Empty)
            throw new ArgumentException("A person is needed for their inquiries.", nameof(personId));

        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListAsync(new InquiryListCriteria(kind, personId == Guid.Empty ? null : personId));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "inquiry", RecordIds: [.. rows.Select(r => r.Id)],
            Detail: kind == InquiryListKind.ForPerson ? $"inquiry list: {kind} {personId}" : $"inquiry list: {kind}"));
        await session.CommitAsync();
    }
}

/// <summary>One activity in a list.</summary>
[CslaImplementProperties]
public partial class ActivityInfo : ReadOnlyBase<ActivityInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid? InquiryId { get; private set; }
    public partial string? ParentNumber { get; private set; }
    public partial string TypeName { get; private set; }
    public partial DateTimeOffset OccurredAt { get; private set; }
    public partial int? DurationMinutes { get; private set; }
    public partial string? Narrative { get; private set; }
    public partial string? NextSteps { get; private set; }
    public partial string? RecordedByName { get; private set; }

    [FetchChild]
    private void FetchChild(ActivityListItemData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(ParentNumberProperty, data.ParentNumber);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(OccurredAtProperty, data.OccurredAt);
        LoadProperty(DurationMinutesProperty, data.DurationMinutes);
        LoadProperty(NarrativeProperty, data.Narrative);
        LoadProperty(NextStepsProperty, data.NextSteps);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
    }
}

/// <summary>Activities on an inquiry, or the recent activities around a person (HOME-1).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ActivityList : ReadOnlyListBase<ActivityList, ActivityInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ActivityList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <param name="id">The inquiry, or the person when <paramref name="forPerson"/> is true.</param>
    /// <param name="forPerson">Recent activities on the person's inquiries.</param>
    [Fetch]
    private async Task Fetch(
        Guid id,
        bool forPerson,
        [Inject] IActivityDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ActivityInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = forPerson ? await dal.ListRecentForPersonAsync(id, 10) : await dal.ListForInquiryAsync(id);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.View, RecordType: "activity", RecordIds: [.. rows.Select(r => r.Id)]));
        await session.CommitAsync();
    }

    /// <summary>Activities on a case (ACT-1), newest first.</summary>
    [Fetch]
    private async Task FetchForCase(
        string kind,
        Guid caseId,
        [Inject] IActivityDal dal,
        [Inject] ICaseDal cases,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ActivityInfo> childPortal)
    {
        if (kind != RecordRef.Case)
            throw new ArgumentOutOfRangeException(nameof(kind));
        await using var session = await sessions.BeginAsync();
        if (await cases.GetVisibleAsync(caseId) is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
                Detail: "activities"));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        }
        var rows = await dal.ListForCaseAsync(caseId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.View, RecordType: "activity", RecordIds: [.. rows.Select(r => r.Id)], CaseId: caseId));
        await session.CommitAsync();
    }
}

/// <summary>A record the user opened recently (HOME-2).</summary>
[CslaImplementProperties]
public partial class RecentViewInfo : ReadOnlyBase<RecentViewInfo>
{
    /// <summary>person or inquiry.</summary>
    public partial string RecordType { get; private set; }
    public partial Guid RecordId { get; private set; }
    public partial string Label { get; private set; }
    public partial DateTimeOffset ViewedAt { get; private set; }

    [FetchChild]
    private void FetchChild(RecentViewData data)
    {
        LoadProperty(RecordTypeProperty, data.RecordType);
        LoadProperty(RecordIdProperty, data.RecordId);
        LoadProperty(LabelProperty, data.Label);
        LoadProperty(ViewedAtProperty, data.ViewedAt);
    }
}

[DataPortalExtensions(Prefix = "Portal")]
public partial class RecentViewList : ReadOnlyListBase<RecentViewList, RecentViewInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(RecentViewList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        [Inject] IRecentDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<RecentViewInfo> childPortal)
    {
        // Reads only the user's own access-log entries; the records' labels are read under the
        // same visibility rules as everywhere else. Showing the list is itself logged.
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListRecentlyViewedAsync(10);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        foreach (var group in rows.GroupBy(r => r.RecordType))
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.Search, RecordType: group.Key, RecordIds: [.. group.Select(r => r.RecordId)], Detail: "recently viewed"));
        await session.CommitAsync();
    }
}

/// <summary>One status change on an inquiry (INQ-8).</summary>
[CslaImplementProperties]
public partial class StatusChangeInfo : ReadOnlyBase<StatusChangeInfo>
{
    public partial string? FromStatus { get; private set; }
    public partial string ToStatus { get; private set; }
    public partial string? Reason { get; private set; }
    public partial DateTimeOffset ChangedAt { get; private set; }
    public partial string? ChangedByName { get; private set; }

    [FetchChild]
    private void FetchChild(StatusChangeData data)
    {
        LoadProperty(FromStatusProperty, data.FromStatus);
        LoadProperty(ToStatusProperty, data.ToStatus);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(ChangedAtProperty, data.ChangedAt);
        LoadProperty(ChangedByNameProperty, data.ChangedByName);
    }
}

/// <summary>An inquiry's opening, closing and reopening, oldest first, with reasons (INQ-8).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class StatusHistoryList : ReadOnlyListBase<StatusHistoryList, StatusChangeInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(StatusHistoryList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <summary>Shown with the inquiry, whose own fetch writes the access log.</summary>
    [Fetch]
    private async Task Fetch(Guid inquiryId, [Inject] IInquiryDal dal, [Inject] IChildDataPortal<StatusChangeInfo> childPortal)
    {
        var rows = await dal.ListStatusHistoryAsync(inquiryId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
