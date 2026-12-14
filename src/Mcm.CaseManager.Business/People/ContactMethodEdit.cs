using System.ComponentModel.DataAnnotations;
using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>
/// A phone, email, address or other way to reach a person, with whether MCM may use it and how
/// (PER-2, PER-3).
/// </summary>
[CslaImplementProperties]
public partial class ContactMethodEdit : BusinessBase<ContactMethodEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Kind")]
    public partial string Kind { get; set; }

    [Display(Name = "Phone, email or address")]
    [Required(ErrorMessage = "Enter the phone, email or address, or remove this row.")]
    [StringLength(500)]
    public partial string Value { get; set; }

    [Display(Name = "Safe to use?")]
    public partial string Safety { get; set; }

    [Display(Name = "Instructions")]
    [StringLength(500)]
    public partial string? Instructions { get; set; }

    [Display(Name = "Preferred")]
    public partial bool IsPreferred { get; set; }

    [Display(Name = "Still in use")]
    public partial bool IsCurrent { get; set; }

    /// <summary>
    /// The organization connection this is a work contact for (PRO-5), as a Guid string; empty
    /// for a personal one. Work contact details show in the professional directory.
    /// </summary>
    [Display(Name = "Work contact for")]
    public partial string? PersonOrganizationId { get; set; }

    public bool IsSafe => Safety == PersonValues.SafetySafe;

    public bool IsUnsafe => Safety == PersonValues.SafetyUnsafe;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new OneOfRule(KindProperty, PersonValues.ContactKinds, allowEmpty: false, "Choose phone, email, address, social media or other."));
        BusinessRules.AddRule(new OneOfRule(SafetyProperty, PersonValues.Safety, allowEmpty: false, "Say whether this is safe to use."));
        BusinessRules.AddRule(new ContactValueRule(ValueProperty, KindProperty));
        BusinessRules.AddRule(new Csla.Rules.CommonRules.Dependency(KindProperty, ValueProperty));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(KindProperty, "phone");
        LoadProperty(SafetyProperty, PersonValues.SafetyUnknown);
        LoadProperty(IsCurrentProperty, true);
        LoadProperty(PersonOrganizationIdProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(ContactMethodData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ValueProperty, data.Value);
        LoadProperty(SafetyProperty, data.Safety);
        LoadProperty(InstructionsProperty, data.Instructions);
        LoadProperty(IsPreferredProperty, data.IsPreferred);
        LoadProperty(IsCurrentProperty, data.IsCurrent);
        LoadProperty(PersonOrganizationIdProperty, data.PersonOrganizationId?.ToString());
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IPersonDal dal)
        => LoadProperty(IdProperty, await dal.InsertContactMethodAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.UpdateContactMethodAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.DeleteContactMethodAsync(personId, ReadProperty(IdProperty));

    private ContactMethodData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(KindProperty), ReadProperty(ValueProperty).Trim(),
        ReadProperty(SafetyProperty),
        string.IsNullOrWhiteSpace(ReadProperty(InstructionsProperty)) ? null : ReadProperty(InstructionsProperty)!.Trim(),
        ReadProperty(IsPreferredProperty), ReadProperty(IsCurrentProperty),
        Guid.TryParse(ReadProperty(PersonOrganizationIdProperty), out var connection) ? connection : null);
}

public partial class ContactMethodList : BusinessListBase<ContactMethodList, ContactMethodEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ContactMethodData> rows, [Inject] IChildDataPortal<ContactMethodEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}
