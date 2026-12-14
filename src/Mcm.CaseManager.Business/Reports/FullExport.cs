using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Reports;

/// <summary>
/// ADM-3: whether the user may make the full export, and if not, why. The export itself is a
/// download (the web project's FullExportEndpoints), checked again on the server when it starts.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class FullExportAccess : ReadOnlyBase<FullExportAccess>
{
    /// <summary>Why the user may not, or null when they may.</summary>
    public partial string? Refusal { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(FullExportAccess), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch([Inject] IFullExportDal dal)
    {
        var refusal = await dal.RefusalAsync();
        LoadProperty(RefusalProperty, refusal);
    }
}
