using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>One line of a case timeline (CASE-9).</summary>
[CslaImplementProperties]
public partial class CaseTimelineEntry : ReadOnlyBase<CaseTimelineEntry>
{
    public partial DateTimeOffset At { get; private set; }

    /// <summary>The record holds a date without a time: show the date only.</summary>
    public partial bool DateOnly { get; private set; }

    /// <summary>One of <see cref="CaseTimelineKinds"/>.</summary>
    public partial string Kind { get; private set; }
    public partial string Title { get; private set; }
    public partial string? Detail { get; private set; }
    public partial string? Who { get; private set; }
    public partial Guid? LinkId { get; private set; }

    [FetchChild]
    private void FetchChild(CaseTimelineData data)
    {
        LoadProperty(AtProperty, data.At);
        LoadProperty(DateOnlyProperty, data.DateOnly);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(DetailProperty, data.Detail);
        LoadProperty(WhoProperty, data.Who);
        LoadProperty(LinkIdProperty, data.LinkId);
    }
}

public partial class CaseTimelineEntryList : ReadOnlyListBase<CaseTimelineEntryList, CaseTimelineEntry>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CaseTimelineData> rows, [Inject] IChildDataPortal<CaseTimelineEntry> childPortal)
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
/// A case's timeline (CASE-9), oldest first. Visibility of the case and of each activity, file
/// and task is checked in SQL. Viewing it is recorded in the access log, with the activities,
/// files and tasks it lists.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseTimeline : ReadOnlyBase<CaseTimeline>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }
    public partial CaseTimelineEntryList Entries { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(CaseTimeline), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid caseId, [Inject] ICaseDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<CaseTimelineEntryList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var summary = await dal.GetVisibleAsync(caseId);
        var rows = summary is null ? null : await dal.GetTimelineAsync(caseId);
        if (summary is null || rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
                Detail: "timeline"));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        }
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(NumberProperty, summary.Number);
        LoadProperty(EntriesProperty, await listPortal.FetchChildAsync(rows));

        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId, Detail: "timeline"));
        foreach (var (kind, type) in Logged)
        {
            var ids = rows.Where(r => r.Kind == kind && r.LinkId is not null).Select(r => r.LinkId!.Value).Distinct().ToList();
            if (ids.Count > 0)
                await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: type, RecordIds: ids, CaseId: caseId, Detail: "case timeline"));
        }
        await session.CommitAsync();
    }

    /// <summary>Timeline kinds whose lines show something from the record itself, and their access-log record type.</summary>
    private static readonly (string Kind, string Type)[] Logged =
    [
        (CaseTimelineKinds.Activity, "activity"),
        (CaseTimelineKinds.File, "document"),
        (CaseTimelineKinds.Task, "task"),
        (CaseTimelineKinds.Consent, "consent"),
        (CaseTimelineKinds.Publicity, "publicity"),
        (CaseTimelineKinds.Referral, "referral"),
        (CaseTimelineKinds.Finding, "finding"),
    ];
}
