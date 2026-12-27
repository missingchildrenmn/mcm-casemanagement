using Csla;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>
/// Someone on the intake form who will be on the case once it is accepted (INQ-13): a new person,
/// or one already recorded. When people on record may be the same (PER-5), one must be chosen or
/// ruled out, so accepting never makes a duplicate unseen.
/// </summary>
[CslaImplementProperties]
public partial class IntakePersonEdit : BusinessBase<IntakePersonEdit>
{
    public const string New = "new";
    public const string Existing = "existing";

    public partial string Kind { get; private set; }
    public partial Guid? ContactId { get; private set; }
    public partial string FullName { get; private set; }

    /// <summary>What the form says besides the name, to tell who they are.</summary>
    public partial string Details { get; private set; }

    /// <summary>"new", "existing", or empty while it still has to be chosen.</summary>
    public partial string Choice { get; private set; }

    public partial Guid? PersonId { get; private set; }
    public partial string? PersonName { get; private set; }

    /// <summary>People on record who may be the same.</summary>
    public partial IntakeMatchList Matches { get; private set; }

    public string RoleName => ParticipantRoles.DisplayName(IntakePersonKinds.Role(Kind));

    /// <summary>They are a person already on record.</summary>
    public void ChooseExisting(Guid personId, string? name)
    {
        LoadProperty(PersonNameProperty, name);
        PersonId = personId;
        Choice = Existing;
    }

    /// <summary>They aren't on record yet: accepting adds them.</summary>
    public void ChooseNew()
    {
        LoadProperty(PersonNameProperty, null);
        PersonId = null;
        Choice = New;
    }

    internal IntakePersonChoice ToChoice() => new(ReadProperty(KindProperty), ReadProperty(ContactIdProperty),
        ReadProperty(ChoiceProperty) == Existing ? ReadProperty(PersonIdProperty) : null);

    [CreateChild]
    private async Task CreateChild([Inject] IChildDataPortal<IntakeMatchList> matchPortal)
        => LoadProperty(MatchesProperty, await matchPortal.CreateChildAsync());

    [FetchChild]
    private async Task FetchChild(IntakePersonData data, [Inject] IPersonDal people, [Inject] IAuditDal audit, [Inject] IChildDataPortal<IntakeMatchList> matchPortal)
    {
        var name = PersonValues.FullName(data.GivenName, data.FamilyName);
        var matches = (await people.FindDuplicatesAsync(new DuplicateCheckData(null, [name], data.BirthDate, data.BirthYear,
            data.Phone is null ? [] : [data.Phone], data.Email is null ? [] : [data.Email]))).ToList();
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "person", RecordIds: [.. matches.Select(m => m.Id)],
            Detail: "duplicate check"));

        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ContactIdProperty, data.ContactId);
        LoadProperty(FullNameProperty, name);
        LoadProperty(DetailsProperty, string.Join(" · ", new[]
        {
            data.Relation, data.BirthDate is { } born ? $"born {born:MM/dd/yyyy}" : data.BirthYear is { } year ? $"born about {year}" : null,
            data.Phone, data.Email, data.Address,
        }.Where(x => !string.IsNullOrWhiteSpace(x))));
        LoadProperty(ChoiceProperty, New);
        LoadProperty(PersonNameProperty, null);
        // The caller's own person record is the likeliest one for whoever asks for help.
        if (data.CallerPersonId is { } caller)
        {
            matches.RemoveAll(m => m.Id == caller);
            matches.Insert(0, new PersonDuplicateData(caller, data.CallerPersonName ?? "The caller", string.Empty, null, null, 1, "linked as the caller"));
        }
        if (data.CallerPersonId is { } same && string.Equals(data.CallerPersonName, name, StringComparison.OrdinalIgnoreCase))
        {
            LoadProperty(PersonIdProperty, same);
            LoadProperty(PersonNameProperty, data.CallerPersonName);
            LoadProperty(ChoiceProperty, Existing);
        }
        else if (matches.Count > 0)
        {
            LoadProperty(ChoiceProperty, string.Empty);
        }
        LoadProperty(MatchesProperty, await matchPortal.FetchChildAsync(matches));
        await BusinessRules.CheckRulesAsync();
    }

    // The intake stores the choices with its decision.
    [UpdateChild]
    private void UpdateChild()
    {
    }
}

/// <summary>The people on the intake form who still have to be matched to a person record.</summary>
public partial class IntakePersonList : BusinessListBase<IntakePersonList, IntakePersonEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<IntakePersonData> rows, [Inject] IChildDataPortal<IntakePersonEdit> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        AllowNew = false;
        AllowRemove = false;
    }
}

/// <summary>People on record who may be someone on the intake form.</summary>
public partial class IntakeMatchList : ReadOnlyListBase<IntakeMatchList, PersonDuplicateInfo>
{
    [CreateChild]
    private void CreateChild() => IsReadOnly = true;

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonDuplicateData> rows, [Inject] IChildDataPortal<PersonDuplicateInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
