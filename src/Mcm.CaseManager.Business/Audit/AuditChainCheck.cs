using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Audit;

/// <summary>
/// Walks both audit hash chains and reports any break (requirements AUD-3). Administrators and
/// Directors only.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class AuditChainCheck : CommandBase<AuditChainCheck>
{
    public partial long ChangeEntriesChecked { get; private set; }
    public partial string? ChangeProblem { get; private set; }
    public partial long? ChangeFirstBrokenId { get; private set; }
    public partial long AccessEntriesChecked { get; private set; }
    public partial string? AccessProblem { get; private set; }
    public partial long? AccessFirstBrokenId { get; private set; }

    public bool IsIntact => ChangeFirstBrokenId is null && AccessFirstBrokenId is null;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(AuditChainCheck),
            new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator, McmRoles.Director));
    }

    [Execute]
    private async Task Execute([Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        // One unit of work: the check and its access-log entry share a request id (AUD-2).
        await using var session = await sessions.BeginAsync();
        var change = await audit.VerifyChainAsync("change");
        var access = await audit.VerifyChainAsync("access");
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, Detail: "audit chain check"));
        await session.CommitAsync();
        LoadProperty(ChangeEntriesCheckedProperty, change.EntriesChecked);
        LoadProperty(ChangeProblemProperty, change.Problem);
        LoadProperty(ChangeFirstBrokenIdProperty, change.FirstBrokenId);
        LoadProperty(AccessEntriesCheckedProperty, access.EntriesChecked);
        LoadProperty(AccessProblemProperty, access.Problem);
        LoadProperty(AccessFirstBrokenIdProperty, access.FirstBrokenId);
    }
}
