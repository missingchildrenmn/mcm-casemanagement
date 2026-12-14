using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The limited case lookup (CASE-11) and tip contacts (CASE-31).</summary>
[TestClass]
public sealed class CaseLookupTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<CaseParticipantEdit> AddAsync(CslaTestHost host, Guid caseId, Guid personId, string role, bool? tipContact = null)
    {
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = personId;
        p.Role = role;
        if (tipContact is { } on)
            p.IsTipContact = on;
        return await p.SaveAsync();
    }

    private static async Task AddPoliceNumberAsync(Guid caseId, string number)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.external_reference (case_id, kind, agency, reference_number)
            VALUES (@caseId, 'law_enforcement', 'Example Police', @number)
            """, new { caseId, number }));
        await s.CommitAsync();
    }

    /// <summary>A professional at a new organization, with a work phone.</summary>
    private static async Task<Guid> AddProfessionalAsync(string family)
    {
        var admin = await TestData.CreateUserAsync("administrator");
        Guid organization;
        await using (var adminHost = HostFor(await SignInAsync(admin)))
        {
            var o = await adminHost.GetDataPortal<OrganizationEdit>().PortalCreateAsync();
            o.Name = Unique("Example Police Department ");
            o.Kind = "law_enforcement";
            organization = (await o.SaveAsync()).Id;
        }
        var person = await TestData.CreatePersonAsync("Sample", family);
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        var c = await host.GetDataPortal<PersonOrganizationEdit>().PortalCreateAsync(person);
        c.OrganizationId = organization.ToString();
        c.Title = "Detective";
        c = await c.SaveAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.contact_method (person_id, kind, value, person_organization_id)
            VALUES (@person, 'phone', '555-0142', @connection)
            """, new { person, connection = c.Id }));
        await s.CommitAsync();
        return person;
    }

    [TestMethod]
    public async Task TheLookupFindsAnyCaseAndShowsOnlyWhoToContact()
    {
        var lead = await TestData.CreateUserAsync("case_worker");
        var intake = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        var family = Unique("Quillfeather");
        var subject = await TestData.CreatePersonAsync("Marisol", family);
        var detective = await AddProfessionalAsync(Unique("Detective"));
        var police = "MPD-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            await AddAsync(host, caseId, subject, ParticipantRoles.Subject);
            await AddAsync(host, caseId, detective, ParticipantRoles.LawEnforcement);
        }
        await AddPoliceNumberAsync(caseId, police);

        await using var intakeHost = HostFor(await SignInAsync(intake));
        // A misspelled name finds it, though the intake member isn't on the case.
        var byName = await intakeHost.GetDataPortal<CaseLookup>().PortalFetchAsync("Marisol " + family.Replace("feather", "fether", StringComparison.Ordinal), string.Empty, false);
        var found = byName.Single(c => c.Id == caseId);
        Assert.IsFalse(found.CanSee);
        Assert.IsTrue(found.IsOpen);
        StringAssert.Contains(found.SubjectNames, family);
        Assert.IsNotNull(found.LeadName);
        var tip = found.TipContacts.Single();
        StringAssert.StartsWith(tip.Organization, "Detective, Example Police Department");
        StringAssert.Contains(tip.WorkContacts, "555-0142");
        // The intake team can't open cases at all.
        await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(() => intakeHost.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId));

        // A police case number, however it is typed, and it comes first.
        var byNumber = await intakeHost.GetDataPortal<CaseLookup>().PortalFetchAsync("Marisol " + family, " " + police.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal), true);
        Assert.AreEqual(caseId, byNumber[0].Id);
        Assert.AreEqual("police case number", byNumber[0].MatchedOn);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(2, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @intake AND action = 'case-lookup' AND @caseId = ANY(record_ids)",
            new { intake, caseId }));
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @intake AND action = 'case-lookup' AND detail LIKE 'automatic%'",
            new { intake }));
    }

    [TestMethod]
    public async Task ACaseAboutAProtectedPersonShowsOnlyThatOneExists()
    {
        var director = await TestData.CreateUserAsync("director");
        var intake = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        var family = Unique("Thistlewood");
        var member = await TestData.CreatePersonAsync("Orla", family);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
                SELECT @member, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer'
                """, new { member }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
            await AddAsync(host, caseId, member, ParticipantRoles.Subject);

        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var hidden = (await host.GetDataPortal<CaseLookup>().PortalFetchAsync("Orla " + family, string.Empty, false)).Single();
            Assert.IsTrue(hidden.Hidden);
            Assert.IsNull(hidden.Id);
            Assert.IsNull(hidden.Number);
            Assert.AreEqual(string.Empty, hidden.SubjectNames);
            Assert.IsEmpty(hidden.TipContacts);
            Assert.AreEqual(string.Empty, hidden.MatchedOn, "not even what matched");
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var shown = (await host.GetDataPortal<CaseLookup>().PortalFetchAsync("Orla " + family, string.Empty, false)).Single();
            Assert.IsFalse(shown.Hidden);
            Assert.AreEqual(caseId, shown.Id);
        }
    }

    [TestMethod]
    public async Task AnOtherNameMatchesAsWellAsTheSubjectsOwn()
    {
        var lead = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        var stem = Unique("Vanterpool");
        var subject = await TestData.CreatePersonAsync("Kayla", stem + "a");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("INSERT INTO mcm.person_alias (person_id, name) VALUES (@subject, @alias)",
                new { subject, alias = "Kay " + stem + "o" }));
            await s.CommitAsync();
        }
        await using var host = HostFor(await SignInAsync(lead));
        await AddAsync(host, caseId, subject, ParticipantRoles.Subject);

        var found = (await host.GetDataPortal<CaseLookup>().PortalFetchAsync("Kay " + stem + "o", string.Empty, false)).Single(c => c.Id == caseId);
        Assert.AreEqual("other name", found.MatchedOn, "the exact other name wins over a weaker match on the subject's own name");
    }

    [TestMethod]
    public async Task OnlyRecordRolesMayLookCasesUp()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => host.GetDataPortal<CaseLookup>().PortalFetchAsync("Anyone", string.Empty, false));
    }

    [TestMethod]
    public async Task OnlyTheLeadOrADirectorChoosesTipContacts()
    {
        var lead = await TestData.CreateUserAsync("case_worker");
        var helper = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await TestData.AssignAsync(caseId, helper, "edit");
        var professional = await AddProfessionalAsync(Unique("Advocate"));
        var officer = await TestData.CreatePersonAsync("Sample", Unique("Officer"));
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Parent"));

        await using (var host = HostFor(await SignInAsync(helper)))
        {
            // Another case worker gets the default: a law-enforcement contact is one; nobody else can be made one.
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            Assert.IsFalse(p.CanChooseTipContacts);
            p.PersonId = officer;
            p.Role = ParticipantRoles.LawEnforcement;
            Assert.IsTrue(p.IsTipContact);
            p = await p.SaveAsync();
            Assert.ThrowsExactly<Csla.Security.SecurityException>(() => p.IsTipContact = false);
            var other = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            other.PersonId = professional;
            other.Role = ParticipantRoles.Other;
            Assert.ThrowsExactly<Csla.Security.SecurityException>(() => other.IsTipContact = true);
        }

        await using (var host = HostFor(await SignInAsync(lead)))
        {
            // The lead can add a professional, but not someone who isn't one.
            var added = await AddAsync(host, caseId, professional, ParticipantRoles.Other, tipContact: true);
            Assert.IsTrue(added.IsTipContact);
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(() => AddAsync(host, caseId, parent, ParticipantRoles.ParentGuardian, tipContact: true));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }

        // The data layer refuses it too.
        var dal = new Dal.Postgres.CaseParticipantDal(TestDatabase.SessionsFor(helper));
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(() => dal.AddAsync(new CaseParticipantUpdate(
            Guid.Empty, caseId, parent, ParticipantRoles.Friend, null, null, null, true, null, null, 0)));
    }
}
