using System.ComponentModel.DataAnnotations;
using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>
/// A language a person speaks: whether it's their primary language and whether they can
/// interpret in it (PER-11, TEAM-2).
/// </summary>
[CslaImplementProperties]
public partial class PersonLanguageEdit : BusinessBase<PersonLanguageEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Language")]
    public partial Guid LanguageId { get; set; }

    /// <summary>The language's name, for display; set when the language is chosen.</summary>
    public partial string LanguageName { get; private set; }

    [Display(Name = "Primary language")]
    public partial bool IsPrimary { get; set; }

    [Display(Name = "Can interpret")]
    public partial bool CanInterpret { get; set; }

    [Display(Name = "Notes")]
    [StringLength(500)]
    public partial string? Notes { get; set; }

    /// <summary>Chooses the language, keeping its display name with it.</summary>
    public void SetLanguage(LanguageInfo? language)
    {
        LanguageId = language?.Id ?? Guid.Empty;
        LoadProperty(LanguageNameProperty, language?.Name ?? string.Empty);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(LanguageIdProperty, "Choose a language, or remove this row."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonLanguageData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(LanguageIdProperty, data.LanguageId);
        LoadProperty(LanguageNameProperty, data.LanguageName);
        LoadProperty(IsPrimaryProperty, data.IsPrimary);
        LoadProperty(CanInterpretProperty, data.CanInterpret);
        LoadProperty(NotesProperty, data.Notes);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] IPersonDal dal)
        => LoadProperty(IdProperty, await dal.InsertLanguageAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.UpdateLanguageAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] IPersonDal dal)
        => await dal.DeleteLanguageAsync(personId, ReadProperty(IdProperty));

    private PersonLanguageData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(LanguageIdProperty), ReadProperty(LanguageNameProperty),
        ReadProperty(IsPrimaryProperty), ReadProperty(CanInterpretProperty),
        string.IsNullOrWhiteSpace(ReadProperty(NotesProperty)) ? null : ReadProperty(NotesProperty)!.Trim());
}

public partial class PersonLanguageList : BusinessListBase<PersonLanguageList, PersonLanguageEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonLanguageData> rows, [Inject] IChildDataPortal<PersonLanguageEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }

    /// <summary>The primary language, if one is marked.</summary>
    public PersonLanguageEdit? Primary => this.FirstOrDefault(l => l.IsPrimary);
}
