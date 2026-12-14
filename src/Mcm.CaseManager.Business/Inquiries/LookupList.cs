using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>One choice from a lookup list.</summary>
[CslaImplementProperties]
public partial class LookupInfo : ReadOnlyBase<LookupInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }

    /// <summary>A fixed code some list entries carry (an inquiry type's tab), else null.</summary>
    public partial string? Code { get; private set; }

    [FetchChild]
    private void FetchChild(LookupData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(CodeProperty, data.Code);
    }
}

/// <summary>The lookup lists inquiry and activity screens choose from.</summary>
public enum LookupKind
{
    InquiryTypes,
    ActivityTypes,

    /// <summary>Activity types on a case, including those that need signed consent (CASE-28).</summary>
    CaseActivityTypes,

    /// <summary>Team members who can interpret, with their languages (ACT-4).</summary>
    Interpreters,

    /// <summary>Languages, for the language interpreted (ACT-4).</summary>
    Languages,

    /// <summary>Users who work with records, for assignment and follow-up.</summary>
    RecordUsers,
}

[DataPortalExtensions(Prefix = "Portal")]
public partial class LookupList : ReadOnlyListBase<LookupList, LookupInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(LookupList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    public LookupInfo? Find(Guid id) => this.FirstOrDefault(x => x.Id == id);

    public LookupInfo? FindCode(string code) => this.FirstOrDefault(x => x.Code == code);

    [Fetch]
    private async Task Fetch(
        LookupKind kind,
        [Inject] IInquiryDal inquiries,
        [Inject] IActivityDal activities,
        [Inject] IPersonDal people,
        [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = kind switch
        {
            LookupKind.InquiryTypes => await inquiries.ListTypesAsync(),
            LookupKind.ActivityTypes => await activities.ListTypesAsync(),
            LookupKind.CaseActivityTypes => await activities.ListTypesAsync(forCase: true),
            LookupKind.Interpreters => await activities.ListInterpretersAsync(),
            LookupKind.Languages => [.. (await people.ListLanguagesAsync()).Select(l => new LookupData(l.Id, l.Name, null))],
            LookupKind.RecordUsers => await inquiries.ListRecordUsersAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
