using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>A person who may be the same as the one being entered, and why.</summary>
[CslaImplementProperties]
public partial class PersonDuplicateInfo : ReadOnlyBase<PersonDuplicateInfo>
{
    public partial Guid Id { get; private set; }
    public partial string GivenName { get; private set; }
    public partial string FamilyName { get; private set; }
    public partial DateTime? BirthDate { get; private set; }
    public partial int? BirthYear { get; private set; }

    /// <summary>For example "same phone; same date of birth".</summary>
    public partial string Reasons { get; private set; }

    /// <summary>A previously encountered person (PEP-7): "possible match with a PEP".</summary>
    public partial bool IsPep { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    public string FullName => PersonValues.FullName(GivenName, FamilyName);

    [FetchChild]
    private void FetchChild(PersonDuplicateData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(GivenNameProperty, data.GivenName);
        LoadProperty(FamilyNameProperty, data.FamilyName);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(ReasonsProperty, data.Reasons);
        LoadProperty(IsPepProperty, data.IsPep);
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
    }
}

/// <summary>
/// Likely duplicates of a person being entered or edited (PER-5): a similar name or other
/// name, plus the same date of birth (or about the same age), phone or email. Only people the
/// user may see are checked. (Matches with people the user can't see are raised to the
/// Directors instead, LINK-2, from stage 9.)
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonDuplicateList : ReadOnlyListBase<PersonDuplicateList, PersonDuplicateInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PersonDuplicateList),
            new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        PersonEdit person,
        [Inject] IPersonDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonDuplicateInfo> childPortal)
    {
        ArgumentNullException.ThrowIfNull(person);
        var names = new List<string> { person.FullName };
        names.AddRange(person.Aliases.Select(a => a.Name));
        var current = person.ContactMethods.ToList();
        var check = new DuplicateCheckData(
            person.IsNew ? null : person.Id,
            [.. names.Where(n => !string.IsNullOrWhiteSpace(n))],
            person.BirthDate?.Date,
            person.BirthYear,
            [.. current.Where(c => c.Kind == "phone").Select(c => c.Value)],
            [.. current.Where(c => c.Kind == "email").Select(c => c.Value)]);

        await using var session = await sessions.BeginAsync();
        var rows = await dal.FindDuplicatesAsync(check);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;

        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "person", RecordIds: [.. rows.Select(r => r.Id)],
            Detail: "duplicate check"));
        await session.CommitAsync();
    }
}
