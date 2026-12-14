using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Security;

/// <summary>The data layer's view of the current user, from CSLA's principal.</summary>
public sealed class CslaUserContext(ApplicationContext applicationContext) : IUserContext
{
    public Guid? UserId => McmPrincipalFactory.GetUserId(applicationContext.Principal);

    public string? SessionId => McmPrincipalFactory.GetSessionId(applicationContext.Principal);
}
