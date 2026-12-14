using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>One language from the lookup list.</summary>
[CslaImplementProperties]
public partial class LanguageInfo : ReadOnlyBase<LanguageInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }

    [FetchChild]
    private void FetchChild(LanguageData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
    }
}

/// <summary>The languages people can be recorded as speaking (PER-11), in display order.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class LanguageList : ReadOnlyListBase<LanguageList, LanguageInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(LanguageList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch([Inject] IPersonDal dal, [Inject] IChildDataPortal<LanguageInfo> childPortal)
    {
        var rows = await dal.ListLanguagesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
