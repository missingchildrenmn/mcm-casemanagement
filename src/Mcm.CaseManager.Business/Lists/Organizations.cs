using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

// Organizations (REF-3): agencies, police departments, news outlets. A reference list, so
// reading it isn't access-logged; changes are in the change log like every table.

[CslaImplementProperties]
public partial class OrganizationInfo : ReadOnlyBase<OrganizationInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string Kind { get; private set; }
    public partial string? Phone { get; private set; }
    public partial string? Email { get; private set; }
    public partial bool Retired { get; private set; }

    public string KindName => OrganizationKinds.DisplayName(Kind);

    [FetchChild]
    private void FetchChild(OrganizationData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(PhoneProperty, data.Phone);
        LoadProperty(EmailProperty, data.Email);
        LoadProperty(RetiredProperty, data.Retired);
    }
}

/// <summary>Organizations by name; retired ones only when asked (the Administrator's list).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class OrganizationList : ReadOnlyListBase<OrganizationList, OrganizationInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(OrganizationList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.Intake, McmRoles.CaseWorker, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch(bool includeRetired, [Inject] IOrganizationDal dal, [Inject] IChildDataPortal<OrganizationInfo> childPortal)
    {
        var rows = await dal.ListAsync(includeRetired);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>An organization, as the Administrator edits it (REF-3). Retired, never deleted.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class OrganizationEdit : BusinessBase<OrganizationEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Name")]
    [StringLength(200)]
    public partial string Name { get; set; }

    [Display(Name = "Kind")]
    public partial string Kind { get; set; }

    [Display(Name = "Phone")]
    [StringLength(100)]
    public partial string? Phone { get; set; }

    [Display(Name = "Email")]
    [StringLength(200)]
    public partial string? Email { get; set; }

    [Display(Name = "Address")]
    [StringLength(500)]
    public partial string? Address { get; set; }

    [Display(Name = "Website")]
    [StringLength(300)]
    public partial string? Website { get; set; }

    [Display(Name = "Notes")]
    [StringLength(2000)]
    public partial string? Notes { get; set; }

    [Display(Name = "Retired (no longer offered)")]
    public partial bool Retired { get; set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(NameProperty) { MessageText = "A name is needed." });
        BusinessRules.AddRule(new Mcm.CaseManager.Business.People.OneOfRule(KindProperty, OrganizationKinds.All, allowEmpty: false, "Choose what kind of organization it is."));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(OrganizationEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(OrganizationEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(OrganizationEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    [Create]
    private async Task Create()
    {
        LoadProperty(KindProperty, "law_enforcement");
        LoadProperty(PhoneProperty, null);
        LoadProperty(EmailProperty, null);
        LoadProperty(AddressProperty, null);
        LoadProperty(WebsiteProperty, null);
        LoadProperty(NotesProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IOrganizationDal dal)
    {
        var data = await dal.GetAsync(id) ?? throw new RecordNotFoundException("That organization doesn't exist.");
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(PhoneProperty, data.Phone);
        LoadProperty(EmailProperty, data.Email);
        LoadProperty(AddressProperty, data.Address);
        LoadProperty(WebsiteProperty, data.Website);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(VersionProperty, data.Version);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IOrganizationDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IOrganizationDal dal) => LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));

    private OrganizationData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(NameProperty).Trim(), ReadProperty(KindProperty),
        ListText.Clean(ReadProperty(PhoneProperty)), ListText.Clean(ReadProperty(EmailProperty)),
        ListText.Clean(ReadProperty(AddressProperty)), ListText.Clean(ReadProperty(WebsiteProperty)),
        ListText.Clean(ReadProperty(NotesProperty)), ReadProperty(RetiredProperty), ReadProperty(VersionProperty));

}
