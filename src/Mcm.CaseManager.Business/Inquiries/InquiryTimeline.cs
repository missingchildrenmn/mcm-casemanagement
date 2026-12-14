using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// Everything done with an inquiry, oldest first (TIP-10): activities (passing a tip on
/// included), type, status, verification and protection changes, attachments to cases, files,
/// tasks and referrals. Visibility is checked in SQL. Viewing it is recorded in the access log,
/// with the activities, files, tasks and referrals it lists.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class InquiryTimeline : ReadOnlyBase<InquiryTimeline>
{
    public partial Guid InquiryId { get; private set; }
    public partial string Number { get; private set; }
    public partial string? TypeCode { get; private set; }
    public partial CaseTimelineEntryList Entries { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(InquiryTimeline), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid inquiryId, [Inject] IInquiryDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<CaseTimelineEntryList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var inquiry = await dal.GetAsync(inquiryId);
        var rows = inquiry is null ? null : await dal.GetTimelineAsync(inquiryId);
        if (inquiry is null || rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "inquiry", RecordIds: [inquiryId],
                Detail: "timeline"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This inquiry doesn't exist, or you can't see it.");
        }
        LoadProperty(InquiryIdProperty, inquiryId);
        LoadProperty(NumberProperty, inquiry.Number);
        LoadProperty(TypeCodeProperty, inquiry.TypeCode);
        LoadProperty(EntriesProperty, await listPortal.FetchChildAsync(rows));

        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "inquiry", RecordIds: [inquiryId], Detail: "timeline"));
        foreach (var (kind, type) in Logged)
        {
            var ids = rows.Where(r => r.Kind == kind && r.LinkId is not null).Select(r => r.LinkId!.Value).Distinct().ToList();
            if (ids.Count > 0)
                await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: type, RecordIds: ids, Detail: "inquiry timeline"));
        }
        // The numbers of the cases it was attached to are a lookup, as on the tip itself (CASE-11).
        var cases = rows.Where(r => r.Kind == CaseTimelineKinds.TipCase && r.LinkId is not null).Select(r => r.LinkId!.Value).Distinct().ToList();
        if (cases.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case", RecordIds: cases,
                Detail: $"tip's cases: tip {inquiryId}"));
        await session.CommitAsync();
    }

    /// <summary>Timeline kinds whose lines show something from the record itself, and their access-log record type.</summary>
    private static readonly (string Kind, string Type)[] Logged =
    [
        (CaseTimelineKinds.Activity, "activity"),
        (CaseTimelineKinds.File, "document"),
        (CaseTimelineKinds.Task, "task"),
        (CaseTimelineKinds.Referral, "referral"),
    ];
}
