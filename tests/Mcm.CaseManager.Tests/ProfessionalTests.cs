using Csla;
using Dapper;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Organizations (REF-3), professionals' connections (PRO-1), notes (PRO-6) and the directory (PRO-5, PRO-7).</summary>
[TestClass]
public sealed class ProfessionalTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<Guid> AddOrganizationAsync(string name)
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var o = await host.GetDataPortal<OrganizationEdit>().PortalCreateAsync();
        o.Name = name;
        o.Kind = "law_enforcement";
        o.Phone = "555-0100";
        o = await o.SaveAsync();
        return o.Id;
    }

    [TestMethod]
    public async Task OnlyTheAdministratorChangesOrganizationsAndRecordRolesReadThem()
    {
        var name = Unique("Example Police ");
        var id = await AddOrganizationAsync(name);
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        var list = await host.GetDataPortal<OrganizationList>().PortalFetchAsync(false);
        Assert.IsTrue(list.Any(o => o.Id == id && o.Name == name));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => host.GetDataPortal<OrganizationEdit>().PortalCreateAsync());

        // The name stays unique, whatever the case.
        var admin = await TestData.CreateUserAsync("administrator");
        await using var adminHost = HostFor(await SignInAsync(admin));
        var copy = await adminHost.GetDataPortal<OrganizationEdit>().PortalCreateAsync();
        copy.Name = name.ToUpperInvariant();
        copy.Kind = "other";
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await copy.SaveAsync());
    }

    [TestMethod]
    public async Task AConnectionMakesAProfessionalShownInTheDirectoryWithWorkContactsOnly()
    {
        var organization = await AddOrganizationAsync(Unique("Sample Sheriff "));
        var family = Unique("Detective");
        var person = await TestData.CreatePersonAsync("Sample", family);
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));

        var c = await host.GetDataPortal<PersonOrganizationEdit>().PortalCreateAsync(person);
        Assert.IsFalse(c.IsValid, "An organization is needed.");
        c.OrganizationId = organization.ToString();
        c.Title = "Detective, missing persons";
        c.ProfessionalTypeId = c.Types.Single(t => t.Name == "Detective").Id.ToString();
        c.FromOn = new DateTime(2024, 1, 2);
        c.ToOn = new DateTime(2023, 1, 1);
        Assert.IsFalse(c.IsValid, "The end can't come before the start.");
        c.ToOn = null;
        c = await c.SaveAsync();

        // A work phone and a personal one.
        var edit = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person);
        var work = await host.GetChildDataPortal<ContactMethodEdit>().CreateChildAsync();
        work.Kind = "phone";
        work.Value = "555-0123";
        work.Safety = PersonValues.SafetySafe;
        work.PersonOrganizationId = c.Id.ToString();
        edit.ContactMethods.Add(work);
        var home = await host.GetChildDataPortal<ContactMethodEdit>().CreateChildAsync();
        home.Kind = "phone";
        home.Value = "555-0199";
        home.Safety = PersonValues.SafetySafe;
        edit.ContactMethods.Add(home);
        // A work email marked unsafe never shows.
        var unsafeEmail = await host.GetChildDataPortal<ContactMethodEdit>().CreateChildAsync();
        unsafeEmail.Kind = "email";
        unsafeEmail.Value = "old@agency.example.org";
        unsafeEmail.Safety = PersonValues.SafetyUnsafe;
        unsafeEmail.PersonOrganizationId = c.Id.ToString();
        edit.ContactMethods.Add(unsafeEmail);
        edit = await edit.SaveAsync();

        var directory = await host.GetDataPortal<ProfessionalDirectory>().PortalFetchAsync(family);
        var entry = directory.Single(e => e.PersonId == person);
        Assert.AreEqual("Detective, missing persons", entry.Connections.Single().Title);
        Assert.AreEqual("555-0123", entry.WorkContacts.Single().Value, "Only the work contact shows.");
        Assert.IsFalse(entry.IsPast);

        // Searching by the organization finds them too.
        var byOrganization = await host.GetDataPortal<ProfessionalDirectory>().PortalFetchAsync("sample sheriff");
        Assert.IsTrue(byOrganization.Any(e => e.PersonId == person));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @worker AND action = 'search' AND detail LIKE 'professional directory:%' AND @person = ANY(record_ids))",
            new { worker, person }));

        // Reporters can't see the directory.
        var reporter = await TestData.CreateUserAsync("reporter");
        await using var reporterHost = HostFor(await SignInAsync(reporter));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => reporterHost.GetDataPortal<ProfessionalDirectory>().PortalFetchAsync(string.Empty));

        // Removing the connection keeps the phone, as a personal one.
        await host.GetDataPortal<DeletePersonOrganizationCommand>().PortalExecuteAsync(c.Id);
        var after = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person);
        Assert.IsTrue(after.ContactMethods.Any(m => m.Value == "555-0123" && string.IsNullOrEmpty(m.PersonOrganizationId)));
        Assert.IsFalse((await host.GetDataPortal<ProfessionalDirectory>().PortalFetchAsync(family)).Any(e => e.PersonId == person));
    }

    [TestMethod]
    public async Task AWorkContactBelongsToOneOfTheSamePersonsConnections()
    {
        var organization = await AddOrganizationAsync(Unique("Example Agency "));
        var first = await TestData.CreatePersonAsync("Sample", Unique("First"));
        var second = await TestData.CreatePersonAsync("Sample", Unique("Second"));
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        var c = await host.GetDataPortal<PersonOrganizationEdit>().PortalCreateAsync(first);
        c.OrganizationId = organization.ToString();
        c = await c.SaveAsync();

        var edit = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(second);
        var work = await host.GetChildDataPortal<ContactMethodEdit>().CreateChildAsync();
        work.Kind = "email";
        work.Value = "someone@agency.example.org";
        work.Safety = PersonValues.SafetySafe;
        work.PersonOrganizationId = c.Id.ToString();
        edit.ContactMethods.Add(work);
        var refused = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await edit.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(refused.BusinessException);
    }

    [TestMethod]
    public async Task ANoteIsChangedByItsAuthorOrADirector()
    {
        var organization = await AddOrganizationAsync(Unique("Example CPS "));
        var person = await TestData.CreatePersonAsync("Sample", Unique("Worker"));
        var author = await TestData.CreateUserAsync("case_worker");
        var other = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");

        await using var host = HostFor(await SignInAsync(author));
        // Notes are for professionals only.
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => host.GetDataPortal<ProfessionalNoteCommand>()
            .PortalExecuteAsync(ProfessionalNoteCommand.Add, person, "Synthetic note"));
        var c = await host.GetDataPortal<PersonOrganizationEdit>().PortalCreateAsync(person);
        c.OrganizationId = organization.ToString();
        c = await c.SaveAsync();
        var noteId = (await host.GetDataPortal<ProfessionalNoteCommand>()
            .PortalExecuteAsync(ProfessionalNoteCommand.Add, person, "Prefers email.")).NoteId;
        await host.GetDataPortal<ProfessionalNoteCommand>().PortalExecuteAsync(ProfessionalNoteCommand.Change, noteId, "Prefers email; quick after hours.");

        await using var otherHost = HostFor(await SignInAsync(other));
        var seen = await otherHost.GetDataPortal<PersonProfessional>().PortalFetchAsync(person);
        var note = seen.Notes.Single();
        Assert.AreEqual("Prefers email; quick after hours.", note.Text);
        Assert.IsNotNull(note.EditedAt);
        Assert.IsFalse(note.CanChange);
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => otherHost.GetDataPortal<ProfessionalNoteCommand>()
            .PortalExecuteAsync(ProfessionalNoteCommand.Remove, noteId, string.Empty));

        await using var directorHost = HostFor(await SignInAsync(director));
        await directorHost.GetDataPortal<ProfessionalNoteCommand>().PortalExecuteAsync(ProfessionalNoteCommand.Remove, noteId, string.Empty);
        Assert.IsEmpty((await directorHost.GetDataPortal<PersonProfessional>().PortalFetchAsync(person)).Notes);
    }
}
