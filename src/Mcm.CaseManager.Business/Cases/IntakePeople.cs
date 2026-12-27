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
    public const string Same = "same";

    public partial string Kind { get; private set; }
    public partial Guid? ContactId { get; private set; }
    public partial string FullName { get; private set; }

    /// <summary>What the form says besides the name, to tell who they are.</summary>
    public partial string Details { get; private set; }

    /// <summary>Who has the same name earlier on the form, such as "the reporting party"; null when nobody does.</summary>
    public partial string? EarlierRole { get; private set; }

    /// <summary>Says which form entry the choice is about, as it was read.</summary>
    public partial string Key { get; private set; }

    /// <summary>"new", "existing", "same", or empty while it still has to be chosen.</summary>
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

    /// <summary>False when the form doesn't say their name.</summary>
    public partial bool CanBeNew { get; private set; }

    /// <summary>They aren't on record yet: accepting adds them.</summary>
    public void ChooseNew()
    {
        if (!CanBeNew)
            throw new InvalidOperationException("Someone without a name on the form can't be added as a new person.");
        LoadProperty(PersonNameProperty, null);
        PersonId = null;
        Choice = New;
    }

    /// <summary>They are the person with the same name earlier on the form.</summary>
    public void ChooseSame()
    {
        if (string.IsNullOrEmpty(EarlierRole))
            throw new InvalidOperationException("Nobody earlier on the form has this name.");
        LoadProperty(PersonNameProperty, null);
        PersonId = null;
        Choice = Same;
    }

    internal IntakePersonChoice ToChoice() => new(ReadProperty(KeyProperty),
        ReadProperty(ChoiceProperty) == Existing ? ReadProperty(PersonIdProperty) : null, ReadProperty(ChoiceProperty) == Same);

    [CreateChild]
    private async Task CreateChild([Inject] IChildDataPortal<IntakeMatchList> matchPortal)
        => LoadProperty(MatchesProperty, await matchPortal.CreateChildAsync());

    [FetchChild]
    private async Task FetchChild(IntakePersonData data, [Inject] IPersonDal people, [Inject] IAuditDal audit, [Inject] IChildDataPortal<IntakeMatchList> matchPortal)
    {
        var name = PersonValues.FullName(data.GivenName, data.FamilyName);
        var matches = (await people.FindDuplicatesAsync(new DuplicateCheckData(null, [name], data.BirthDate, data.BirthYear,
            data.Phone is null ? [] : [data.Phone], data.Email is null ? [] : [data.Email], NameAlone: true))).ToList();
        // The caller's own person record is the likeliest one for whoever asks for help.
        if (data.CallerPersonId is { } caller)
        {
            matches.RemoveAll(m => m.Id == caller);
            matches.Insert(0, new PersonDuplicateData(caller, data.CallerPersonName ?? "The caller", string.Empty, null, null, 1, "linked as the caller"));
        }
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "person", RecordIds: [.. matches.Select(m => m.Id)],
            Detail: "duplicate check"));

        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ContactIdProperty, data.ContactId);
        LoadProperty(KeyProperty, data.Key);
        LoadProperty(CanBeNewProperty, !data.Unnamed);
        LoadProperty(EarlierRoleProperty, data.Earlier is { } earlier ? ParticipantRoles.DisplayName(IntakePersonKinds.Role(earlier.Kind)).ToLowerInvariant() : null);
        LoadProperty(FullNameProperty, name);
        LoadProperty(DetailsProperty, string.Join(" · ", new[]
        {
            data.Relation, data.BirthDate is { } born ? $"born {born:MM/dd/yyyy}" : data.BirthYear is { } year ? $"born about {year}" : null,
            data.Phone, data.Email, data.Address,
        }.Where(x => !string.IsNullOrWhiteSpace(x))));
        LoadProperty(ChoiceProperty, New);
        LoadProperty(PersonNameProperty, null);
        if (data.CallerPersonId is { } same && string.Equals(data.CallerPersonName, name, StringComparison.OrdinalIgnoreCase)
            && data.Earlier is null)
        {
            LoadProperty(PersonIdProperty, same);
            LoadProperty(PersonNameProperty, data.CallerPersonName);
            LoadProperty(ChoiceProperty, Existing);
        }
        else if (data.Earlier is { } first && SharesContact(first, data))
        {
            LoadProperty(ChoiceProperty, Same);
        }
        else if (matches.Count > 0 || data.Earlier is not null)
        {
            LoadProperty(ChoiceProperty, string.Empty);
        }
        LoadProperty(MatchesProperty, await matchPortal.FetchChildAsync(matches));
        await BusinessRules.CheckRulesAsync();
    }

    private static bool SharesContact(IntakePersonData one, IntakePersonData other)
    {
        static string Digits(string? phone) => string.Concat((phone ?? string.Empty).Where(char.IsAsciiDigit));
        return (Digits(one.Phone).Length >= 7 && Digits(one.Phone) == Digits(other.Phone))
            || (one.Email is not null && string.Equals(one.Email, other.Email, StringComparison.OrdinalIgnoreCase));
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
