using System.ComponentModel.DataAnnotations;
using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>Another name a person is known by: alias, nickname or former name (PER-1).</summary>
[CslaImplementProperties]
public partial class PersonAliasEdit : BusinessBase<PersonAliasEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Other name")]
    [Required(ErrorMessage = "Enter the other name, or remove this row.")]
    [StringLength(200)]
    public partial string Name { get; set; }

    [Display(Name = "Kind of name")]
    public partial string Kind { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new OneOfRule(KindProperty, PersonValues.AliasKinds, allowEmpty: false, "Choose what kind of name this is."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(KindProperty, "alias");
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonAliasData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(KindProperty, data.Kind);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IPersonDal dal)
        => LoadProperty(IdProperty, await dal.InsertAliasAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.UpdateAliasAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.DeleteAliasAsync(personId, ReadProperty(IdProperty));

    private PersonAliasData ToData()
        => new(ReadProperty(IdProperty), ReadProperty(NameProperty).Trim(), ReadProperty(KindProperty));
}

public partial class PersonAliasList : BusinessListBase<PersonAliasList, PersonAliasEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonAliasData> rows, [Inject] IChildDataPortal<PersonAliasEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}
