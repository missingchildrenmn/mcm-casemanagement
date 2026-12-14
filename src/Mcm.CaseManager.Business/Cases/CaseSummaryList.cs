using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>
/// The cases the current user may see (CASE-8): their assigned cases, or every case for a
/// Director. The filtering happens in SQL; this object can't widen it.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseSummaryList : ReadOnlyListBase<CaseSummaryList, CaseSummaryInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(CaseSummaryList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        [Inject] ICaseDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<CaseSummaryInfo> childPortal)
    {
        // One unit of work, so the access-log entry shares the read's request id (AUD-2).
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListVisibleAsync();

        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;

        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "case", RecordIds: [.. rows.Select(r => r.Id)],
            Detail: "my cases"));
        await session.CommitAsync();
    }
}
