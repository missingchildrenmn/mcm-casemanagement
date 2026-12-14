using System.Security.Claims;
using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// People (PER-1, PER-2, PER-11) through the business layer and the real database: saving a
/// person with their other names, languages and contact methods, the rules, row versions,
/// who may see people, and the access log.
/// </summary>
[TestClass]
public sealed class PeopleTests
{
    internal static CslaTestHost HostFor(ClaimsPrincipal principal) => CslaTestHost.Create(t => t
        .AsPrincipal(principal)
        .ConfigureServices(services =>
        {
            services.AddMcmPostgres(TestDatabase.AppConnectionString);
            services.AddScoped<IUserContext, CslaUserContext>();
            services.AddSingleton(Uploads);
            services.AddScoped<Mcm.CaseManager.Business.Documents.DocumentFiles>();
        }));

    /// <summary>Shared by every test host, as the application's singleton is.</summary>
    internal static readonly Mcm.CaseManager.Business.Documents.DocumentUploads Uploads = new(TimeProvider.System);

    internal static async Task<ClaimsPrincipal> SignInAsync(Guid userId)
    {
        var user = await TestDatabase.DalFor(null).Users.GetAccessAsync(userId);
        return McmPrincipalFactory.Create(user, "test-session");
    }

    internal static async Task<PersonEdit> NewPersonAsync(CslaTestHost host, string given, string family)
    {
        var person = await host.GetDataPortal<PersonEdit>().PortalCreateAsync();
        person.GivenName = given;
        person.FamilyName = family;
        return person;
    }

    internal static async Task<ContactMethodEdit> AddContactAsync(CslaTestHost host, PersonEdit person, string kind, string value,
        string safety = "unknown", string? instructions = null)
    {
        var contact = await host.GetChildDataPortal<ContactMethodEdit>().CreateChildAsync();
        contact.Kind = kind;
        contact.Value = value;
        contact.Safety = safety;
        contact.Instructions = instructions;
        person.ContactMethods.Add(contact);
        return contact;
    }

    internal static async Task AddAliasAsync(CslaTestHost host, PersonEdit person, string name, string kind = "alias")
    {
        var alias = await host.GetChildDataPortal<PersonAliasEdit>().CreateChildAsync();
        alias.Name = name;
        alias.Kind = kind;
        person.Aliases.Add(alias);
    }

    internal static async Task AddLanguageAsync(CslaTestHost host, PersonEdit person, string name, bool primary = false, bool interpret = false)
    {
        var languages = await host.GetDataPortal<LanguageList>().PortalFetchAsync();
        var language = await host.GetChildDataPortal<PersonLanguageEdit>().CreateChildAsync();
        language.SetLanguage(languages.Single(l => l.Name == name));
        language.IsPrimary = primary;
        language.CanInterpret = interpret;
        person.Languages.Add(language);
    }

    [TestMethod]
    public async Task APersonIsSavedWithTheirNamesLanguagesAndContactMethods()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));

        var person = await NewPersonAsync(host, "Marisol", "Quintero-Vance");
        person.BirthDate = new DateTime(2011, 4, 9);
        person.Gender = "female";
        person.InterpreterNeeded = true;
        await AddAliasAsync(host, person, "Mari", "nickname");
        await AddLanguageAsync(host, person, "Spanish", primary: true);
        await AddLanguageAsync(host, person, "English");
        await AddContactAsync(host, person, "phone", "(651) 555-0142", "safe", "Texts only, after 6 pm");
        await AddContactAsync(host, person, "email", "m.qv@example.org", "unsafe");
        Assert.IsTrue(person.IsSavable, person.BrokenRulesCollection.ToString());

        person = await person.SaveAsync();
        Assert.AreNotEqual(Guid.Empty, person.Id);

        var fetched = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person.Id);
        Assert.AreEqual("Marisol Quintero-Vance", fetched.FullName);
        Assert.AreEqual(new DateTime(2011, 4, 9), fetched.BirthDate);
        Assert.IsTrue(fetched.InterpreterNeeded);
        Assert.AreEqual("Mari", fetched.Aliases.Single().Name);
        Assert.AreEqual("Spanish", fetched.Languages.Primary?.LanguageName);
        Assert.HasCount(2, fetched.Languages);
        var phone = fetched.ContactMethods.Single(c => c.Kind == "phone");
        Assert.IsTrue(phone.IsSafe);
        Assert.AreEqual("Texts only, after 6 pm", phone.Instructions);
        Assert.IsTrue(fetched.ContactMethods.Single(c => c.Kind == "email").IsUnsafe);
    }

    [TestMethod]
    public async Task ChildrenAreAddedChangedAndRemoved()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Tobias", "Wren");
        await AddAliasAsync(host, person, "Toby", "nickname");
        await AddContactAsync(host, person, "phone", "612-555-0101");
        person = await person.SaveAsync();

        person = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person.Id);
        person.Aliases.Clear();
        person.ContactMethods[0].IsCurrent = false;
        await AddContactAsync(host, person, "phone", "612-555-0199", "safe");
        person = await person.SaveAsync();

        var fetched = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person.Id);
        Assert.IsEmpty(fetched.Aliases);
        Assert.HasCount(2, fetched.ContactMethods);
        Assert.IsTrue(fetched.ContactMethods.Single(c => c.Value == "612-555-0101") is { IsCurrent: false });
    }

    [TestMethod]
    public async Task APersonNeedsAName()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await host.GetDataPortal<PersonEdit>().PortalCreateAsync();
        Assert.IsFalse(person.IsValid);

        person.FamilyName = "Okonkwo";
        Assert.IsTrue(person.IsValid, person.BrokenRulesCollection.ToString());
    }

    [TestMethod]
    public async Task BirthRulesAreChecked()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Ines", "Halvorsen");

        person.BirthDate = DateTime.Today.AddDays(2);
        Assert.IsFalse(person.IsValid);

        person.BirthDate = new DateTime(2012, 1, 1);
        person.BirthYear = 2012;
        Assert.IsFalse(person.IsValid, "date of birth and birth year together");

        person.BirthDate = null;
        Assert.IsTrue(person.IsValid, person.BrokenRulesCollection.ToString());

        person.BirthYear = 1700;
        Assert.IsFalse(person.IsValid);
    }

    [TestMethod]
    public async Task OnlyOnePrimaryLanguageAndEachLanguageOnce()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Abdi", "Farah");
        await AddLanguageAsync(host, person, "Somali", primary: true);
        await AddLanguageAsync(host, person, "English", primary: true);
        Assert.IsFalse(person.IsValid);

        person.Languages[1].IsPrimary = false;
        Assert.IsTrue(person.IsValid, person.BrokenRulesCollection.ToString());

        await AddLanguageAsync(host, person, "Somali");
        Assert.IsFalse(person.IsValid);
    }

    [TestMethod]
    [DataRow("phone", "555-01", false)]
    [DataRow("phone", "+1 (612) 555-0123", true)]
    [DataRow("email", "not an email", false)]
    [DataRow("email", "someone@example.org", true)]
    [DataRow("address", "123 Example St, Saint Paul", true)]
    public async Task ContactValuesAreChecked(string kind, string value, bool valid)
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Rena", "Mabry");
        var contact = await AddContactAsync(host, person, kind, value);
        Assert.AreEqual(valid, contact.IsValid, contact.BrokenRulesCollection.ToString());
    }

    /// <summary>A stale copy can't overwrite someone else's save (data-model.md "Conventions").</summary>
    [TestMethod]
    public async Task AStaleCopyIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Lucia", "Brandt");
        person = await person.SaveAsync();

        var first = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person.Id);
        var second = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person.Id);
        first.Notes = "First change.";
        first = await first.SaveAsync();

        // Only a contact method changes in the stale copy: still refused.
        await AddContactAsync(host, second, "phone", "651-555-0177");
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => second.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
    }

    [TestMethod]
    [DataRow("intake")]
    [DataRow("case_worker")]
    [DataRow("director")]
    public async Task RecordRolesCanAddAndSeePeople(string role)
    {
        var creator = await TestData.CreateUserAsync("intake");
        var id = await TestData.CreatePersonAsync("Hollis", "Achterberg");
        var user = await TestData.CreateUserAsync(role);
        await using var host = HostFor(await SignInAsync(user));
        var person = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(id);
        Assert.AreEqual("Hollis", person.GivenName);
        _ = creator;
    }

    [TestMethod]
    [DataRow("administrator")]
    [DataRow("reporter")]
    public async Task RolesWithoutRecordAccessCantSeeOrAddPeople(string role)
    {
        var id = await TestData.CreatePersonAsync("Delphine", "Osei");
        var user = await TestData.CreateUserAsync(role);
        await using var host = HostFor(await SignInAsync(user));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<PersonEdit>().PortalFetchAsync(id));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<PersonEdit>().PortalCreateAsync());
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<PersonSearchList>().PortalFetchAsync("Osei"));
    }

    /// <summary>ADM-8: the database decides; a forged role claim doesn't open people up.</summary>
    [TestMethod]
    public async Task TheDatabaseRefusesPeopleToAUserWithoutARecordRole()
    {
        var id = await TestData.CreatePersonAsync("Corwin", "Lindqvist");
        var admin = await TestData.CreateUserAsync("administrator");
        var forged = McmPrincipalFactory.Create(new UserAccessData(admin, "forged", true, ["intake"]), "forged-session");

        await using var host = HostFor(forged);
        var ex = await Assert.ThrowsAsync<DataPortalException>(
            () => host.GetDataPortal<PersonEdit>().PortalFetchAsync(id));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
        Assert.IsEmpty(await host.GetDataPortal<PersonSearchList>().PortalFetchAsync("Lindqvist"));
    }

    [TestMethod]
    public async Task ViewingAPersonIsAccessLogged()
    {
        var id = await TestData.CreatePersonAsync("Saoirse", "Nakagawa");
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        await host.GetDataPortal<PersonEdit>().PortalFetchAsync(id);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entry = await connection.QuerySingleAsync<(string Action, string RecordType, Guid[] RecordIds)>(
            "SELECT action, record_type, record_ids FROM audit.access_log WHERE user_id = @intake", new { intake });
        Assert.AreEqual(AccessAction.View, entry.Action);
        Assert.AreEqual("person", entry.RecordType);
        CollectionAssert.AreEqual(new[] { id }, entry.RecordIds);
    }

    /// <summary>PER-10: no free-form field that labels a person exists on the person tables.</summary>
    [TestMethod]
    public async Task PeopleHaveNoLabelFields()
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        var columns = (await connection.QueryAsync<string>("""
            SELECT table_name || '.' || column_name FROM information_schema.columns
             WHERE table_schema = 'mcm' AND table_name IN ('person', 'person_alias', 'person_language', 'contact_method')
            """)).ToList();
        string[] labelWords = ["flag", "label", "risk", "warning", "category", "rating"];
        var offenders = columns.Where(c => labelWords.Any(w => c.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.IsEmpty(offenders, string.Join(", ", offenders));
    }

    /// <summary>AUD-1: changes to people and their rows reach the change log, with the user.</summary>
    [TestMethod]
    public async Task ChangesToPeopleAreInTheChangeLog()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Evander", "Ruiz-Takeda");
        await AddContactAsync(host, person, "phone", "763-555-0150");
        person = await person.SaveAsync();

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var tables = (await connection.QueryAsync<string>(
            "SELECT DISTINCT table_name FROM audit.change_log WHERE user_id = @intake", new { intake })).ToList();
        CollectionAssert.IsSubsetOf(new[] { "mcm.person", "mcm.contact_method" }, tables);
    }
}
