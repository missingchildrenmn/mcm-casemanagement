using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.InquiryTests;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Positions and skills (PER-12, TEAM-4), the team directory (TEAM-1 to TEAM-5) and protected people (TEAM-8 to TEAM-12).</summary>
[TestClass]
public sealed class TeamTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task MakeTeamMemberAsync(Guid personId, string position = "Volunteer", DateOnly? ended = null, string? skill = null)
    {
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(personId);
        var positions = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Positions);
        var row = await host.GetChildDataPortal<AffiliationEdit>().CreateChildAsync();
        var type = positions.Single(p => p.Name == position);
        row.SetType(type.Id, type.Name);
        row.StartedOn = new DateTime(2024, 3, 1);
        row.EndedOn = ended?.ToDateTime(TimeOnly.MinValue);
        team.Affiliations.Add(row);
        if (skill is not null)
        {
            var skills = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Skills);
            var s = await host.GetChildDataPortal<PersonSkillEdit>().CreateChildAsync();
            var choice = skills.Single(k => k.Name == skill);
            s.SetSkill(choice.Id, choice.Name, null);
            s.Note = "Synthetic note";
            team.Skills.Add(s);
        }
        Assert.IsTrue(team.IsSavable, team.BrokenRulesCollection.ToString());
        team = await team.SaveAsync();
        Assert.IsTrue(team.IsTeamMember || position == "Donor");
    }

    [TestMethod]
    public async Task OnlyDirectorsChangePositionsAndSkills()
    {
        var person = await TestData.CreatePersonAsync("Aurelie", Unique("Quennell"));
        await MakeTeamMemberAsync(person, skill: "Research");

        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(person);
        Assert.AreEqual("Volunteer", team.Affiliations.Single().TypeName);
        Assert.AreEqual("Research", team.Skills.Single().SkillName);
        team.Skills[0].Note = "Changed by intake";
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => team.SaveAsync());
    }

    [TestMethod]
    public async Task ADirectorCannotChangeTheirOwnPositions()
    {
        var director = await TestData.CreateUserAsync("director");
        var own = await TestData.CreatePersonAsync("Benedikta", Unique("Ostrander"));
        await LinkUserAsync(director, own);
        await using var host = HostFor(await SignInAsync(director));
        var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(own);
        var positions = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Positions);
        var row = await host.GetChildDataPortal<AffiliationEdit>().CreateChildAsync();
        row.SetType(positions[0].Id, positions[0].Name);
        team.Affiliations.Add(row);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => team.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task AnAffiliationCannotEndBeforeItStarts()
    {
        var director = await TestData.CreateUserAsync("director");
        var person = await TestData.CreatePersonAsync("Corisande", Unique("Pellow"));
        await using var host = HostFor(await SignInAsync(director));
        var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(person);
        var row = await host.GetChildDataPortal<AffiliationEdit>().CreateChildAsync();
        var positions = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Positions);
        row.SetType(positions[0].Id, positions[0].Name);
        row.StartedOn = new DateTime(2025, 5, 1);
        row.EndedOn = new DateTime(2025, 4, 1);
        team.Affiliations.Add(row);
        Assert.IsFalse(team.IsSavable);
    }

    /// <summary>TEAM-8, TEAM-9, TEAM-10, TEAM-12: becoming a team member protects existing client history.</summary>
    [TestMethod]
    public async Task ATeamMembersClientHistoryIsForDirectorsAndTheRecorder()
    {
        var recorder = await TestData.CreateUserAsync("intake");
        var colleague = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        Guid personId;
        Guid inquiryId;
        await using (var host = HostFor(await SignInAsync(recorder)))
        {
            var person = await NewPersonAsync(host, "Delphinia", Unique("Harrowgate"));
            person.Notes = "Synthetic client note";
            person.BirthDate = new DateTime(1990, 2, 3);
            await AddAliasAsync(host, person, "Del");
            personId = (await person.SaveAsync()).Id;
            var inquiry = await NewInquiryAsync(host);
            inquiry.SetCallerPerson(personId, "Delphinia");
            inquiryId = (await inquiry.SaveAsync()).Id;
        }

        // Before: the colleague sees everything.
        await using (var host = HostFor(await SignInAsync(colleague)))
        {
            var before = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(personId);
            Assert.IsTrue(before.ClientDataVisible);
            Assert.AreEqual("Synthetic client note", before.Notes);
        }

        await MakeTeamMemberAsync(personId);

        await using (var host = HostFor(await SignInAsync(colleague)))
        {
            var after = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(personId);
            Assert.IsFalse(after.ClientDataVisible);
            Assert.IsFalse(after.CanEdit);
            Assert.IsNull(after.Notes);
            Assert.IsNull(after.BirthDate);
            Assert.IsEmpty(after.Aliases);
            Assert.AreEqual("Delphinia", after.GivenName, "directory details stay visible");

            var inquiries = await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, personId);
            Assert.IsEmpty(inquiries);
            var hidden = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiryId));
            Assert.IsInstanceOfType<RecordNotFoundException>(hidden.BusinessException);
            var history = await Assert.ThrowsAsync<DataPortalException>(
                () => host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, personId));
            Assert.IsInstanceOfType<RecordNotFoundException>(history.BusinessException);

            after.GivenName = "Changed";
            var refused = await Assert.ThrowsAsync<DataPortalException>(() => after.SaveAsync());
            Assert.IsNotInstanceOfType<ArgumentException>(refused.BusinessException);
        }

        // TEAM-10: the intake team member who recorded it keeps the inquiry.
        await using (var host = HostFor(await SignInAsync(recorder)))
            Assert.AreEqual(inquiryId, (await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiryId)).Id);

        await using (var host = HostFor(await SignInAsync(director)))
        {
            var full = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(personId);
            Assert.IsTrue(full.ClientDataVisible);
            Assert.AreEqual("Synthetic client note", full.Notes);
            Assert.HasCount(1, await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, personId));
        }
    }

    /// <summary>TEAM-12: a former team member stays protected.</summary>
    [TestMethod]
    public async Task AFormerTeamMemberStaysProtected()
    {
        var person = await TestData.CreatePersonAsync("Evander", Unique("Lisle"));
        await MakeTeamMemberAsync(person, ended: new DateOnly(2025, 1, 31));
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        Assert.IsFalse((await host.GetDataPortal<PersonEdit>().PortalFetchAsync(person)).ClientDataVisible);
    }

    /// <summary>TEAM-11: nobody sees their own file, Directors included.</summary>
    [TestMethod]
    public async Task NobodySeesTheirOwnFile()
    {
        var director = await TestData.CreateUserAsync("director");
        var other = await TestData.CreateUserAsync("intake");
        Guid self;
        Guid inquiryId;
        await using (var host = HostFor(await SignInAsync(other)))
        {
            var person = await NewPersonAsync(host, "Fenella", Unique("Grisedale"));
            person.Notes = "Synthetic note about the user";
            self = (await person.SaveAsync()).Id;
            var inquiry = await NewInquiryAsync(host);
            inquiry.SetCallerPerson(self, "Fenella");
            inquiryId = (await inquiry.SaveAsync()).Id;
        }
        await LinkUserAsync(director, self);

        await using var own = HostFor(await SignInAsync(director));
        var record = await own.GetDataPortal<PersonEdit>().PortalFetchAsync(self);
        Assert.IsFalse(record.ClientDataVisible);
        Assert.IsNull(record.Notes);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => own.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiryId));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
    }

    /// <summary>TEAM-1, TEAM-2, TEAM-3, TEAM-5: every role searches the directory by language, interpreting and skill.</summary>
    [TestMethod]
    public async Task TheDirectoryFindsTeamMembersByLanguageAndSkill()
    {
        var family = Unique("Directoria");
        var director = await TestData.CreateUserAsync("director");
        Guid interpreter;
        Guid speaker;
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var a = await NewPersonAsync(host, "Gwenllian", family);
            await AddLanguageAsync(host, a, "English", primary: true);
            await AddLanguageAsync(host, a, "Somali", interpret: true);
            await AddContactAsync(host, a, "email", "gwen@example.org");
            interpreter = (await a.SaveAsync()).Id;
            var b = await NewPersonAsync(host, "Hartley", family);
            await AddLanguageAsync(host, b, "Somali", primary: true);
            speaker = (await b.SaveAsync()).Id;
            var notTeam = await NewPersonAsync(host, "Ignatia", family);
            await AddLanguageAsync(host, notTeam, "Somali", primary: true);
            notTeam = await notTeam.SaveAsync();
        }
        await MakeTeamMemberAsync(interpreter, skill: "Social work background");
        await MakeTeamMemberAsync(speaker);
        var former = await TestData.CreatePersonAsync("Jolyon", family);
        await MakeTeamMemberAsync(former, ended: new DateOnly(2025, 1, 1));

        var reporter = await TestData.CreateUserAsync("reporter");
        await using var reporterHost = HostFor(await SignInAsync(reporter));
        var languages = await reporterHost.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Languages);
        var skills = await reporterHost.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Skills);
        var somali = languages.Single(l => l.Name == "Somali").Id;
        var socialWork = skills.Single(s => s.Name == "Social work background").Id;
        var portal = reporterHost.GetDataPortal<TeamDirectory>();

        var all = await portal.PortalFetchAsync(Guid.Empty, false, Guid.Empty, family, Guid.Empty);
        CollectionAssert.AreEquivalent(new[] { interpreter, speaker }, all.Select(m => m.PersonId).ToArray(),
            "current team members only: not a non-member, not a former member");
        var gwen = all.Single(m => m.PersonId == interpreter);
        StringAssert.Contains(gwen.Languages, "Somali (interprets)");
        Assert.AreEqual("gwen@example.org", gwen.Contacts);
        Assert.AreEqual("Volunteer", gwen.Positions);

        Assert.HasCount(2, await portal.PortalFetchAsync(somali, false, Guid.Empty, family, Guid.Empty));
        Assert.AreEqual(interpreter, (await portal.PortalFetchAsync(somali, true, Guid.Empty, family, Guid.Empty)).Single().PersonId);
        Assert.AreEqual(interpreter, (await portal.PortalFetchAsync(Guid.Empty, false, socialWork, family, Guid.Empty)).Single().PersonId);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @reporter AND detail LIKE 'team directory:%' AND @interpreter = ANY(record_ids))",
            new { reporter, interpreter }));
    }

    /// <summary>A position that isn't a team position lists nobody and protects nothing.</summary>
    [TestMethod]
    public async Task OnlyTeamPositionsProtect()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var name = Unique("Supporter ");
        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.AffiliationTypes);
            Assert.IsTrue(item.IsTeam, "new positions are team positions unless unticked");
            item.Name = name;
            item.IsTeam = false;
            item = await item.SaveAsync();
            Assert.IsFalse((await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.AffiliationTypes, item.Id)).IsTeam);
        }
        var person = await TestData.CreatePersonAsync("Kerensa", Unique("Tolliver"));
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(person);
            var positions = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Positions);
            var row = await host.GetChildDataPortal<AffiliationEdit>().CreateChildAsync();
            var type = positions.Single(p => p.Name == name);
            row.SetType(type.Id, type.Name);
            team.Affiliations.Add(row);
            team = await team.SaveAsync();
            Assert.IsFalse(team.IsTeamMember);
        }
        var intake = await TestData.CreateUserAsync("intake");
        await using var intakeHost = HostFor(await SignInAsync(intake));
        Assert.IsTrue((await intakeHost.GetDataPortal<PersonEdit>().PortalFetchAsync(person)).ClientDataVisible);
    }

    /// <summary>TEAM-12: a position someone has held can't stop being a team position.</summary>
    [TestMethod]
    public async Task AHeldTeamPositionStaysATeamPosition()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var name = Unique("Mentor ");
        Guid typeId;
        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.AffiliationTypes);
            item.Name = name;
            typeId = (await item.SaveAsync()).Id;
        }
        var person = await TestData.CreatePersonAsync("Nerissa", Unique("Quayle"));
        await MakeTeamMemberAsync(person, position: name);

        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var item = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.AffiliationTypes, typeId);
            item.IsTeam = false;
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => item.SaveAsync());
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }

        await using var s = await TestDatabase.SessionsFor(admin).BeginAsync();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.affiliation_type SET is_team = false WHERE id = @typeId", new { typeId })));
    }

    /// <summary>TEAM-9: a team member's contacts and age from their time as a client stay hidden.</summary>
    [TestMethod]
    public async Task ATeamMembersClientContactsAndAgeStayHidden()
    {
        var family = Unique("Ravensworth");
        var intake = await TestData.CreateUserAsync("intake");
        Guid personId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var person = await NewPersonAsync(host, "Ottilie", family);
            person.BirthDate = new DateTime(1988, 7, 9);
            await AddContactAsync(host, person, "phone", "612-555-0171", "unsafe", "Synthetic: never call");
            await AddContactAsync(host, person, "phone", "612-555-0172", "safe", "Synthetic: texts only");
            await AddContactAsync(host, person, "address", "1 Synthetic Way, Testville, MN", "safe");
            personId = (await person.SaveAsync()).Id;
        }
        await MakeTeamMemberAsync(personId);

        var colleague = await TestData.CreateUserAsync("intake");
        await using var other = HostFor(await SignInAsync(colleague));
        var seen = await other.GetDataPortal<PersonEdit>().PortalFetchAsync(personId);
        Assert.AreEqual("612-555-0172", seen.ContactMethods.Single().Value);
        Assert.IsNull(seen.ContactMethods.Single().Instructions);

        var search = await other.GetDataPortal<PersonSearchList>().PortalFetchAsync("612-555-0171");
        Assert.IsFalse(search.Any(r => r.Id == personId), "the unsafe number doesn't lead to them");

        var candidate = await NewPersonAsync(other, "Ottilie", family);
        candidate.BirthDate = new DateTime(1988, 7, 9);
        var duplicates = await other.GetDataPortal<PersonDuplicateList>().PortalFetchAsync(candidate);
        Assert.IsFalse(duplicates.Any(d => d.Id == personId), "a matching date of birth is not a reason the colleague may see");

        // A Director, who may see it, is warned.
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var check = await NewPersonAsync(directorHost, "Ottilie", family);
        check.BirthDate = new DateTime(1988, 7, 9);
        var seenByDirector = await directorHost.GetDataPortal<PersonDuplicateList>().PortalFetchAsync(check);
        StringAssert.Contains(seenByDirector.Single(d => d.Id == personId).Reasons, "same date of birth");
    }

    /// <summary>TEAM-12: a Director ends a team position; removing the only one would lift protection.</summary>
    [TestMethod]
    public async Task TheOnlyTeamPositionCannotBeRemoved()
    {
        var person = await TestData.CreatePersonAsync("Oriel", Unique("Fothergill"));
        await MakeTeamMemberAsync(person);
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(person);
        team.Affiliations.RemoveAt(0);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => team.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        team = await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(person);
        team.Affiliations[0].EndedOn = new DateTime(2025, 6, 30);
        team = await team.SaveAsync();
        Assert.IsTrue(team.IsTeamMember);
    }

    /// <summary>The user who does a task on a person keeps it when the person joins the team.</summary>
    [TestMethod]
    public async Task ATaskOwnerKeepsTheirTaskWhenThePersonIsProtected()
    {
        var person = await TestData.CreatePersonAsync("Perpetua", Unique("Haverstock"));
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Person, person);
        task.Title = "Synthetic follow-up";
        var taskId = (await task.SaveAsync()).Id;
        await MakeTeamMemberAsync(person);
        Assert.AreEqual(taskId, (await host.GetDataPortal<TaskEdit>().PortalFetchAsync(taskId)).Id);

        var colleague = await TestData.CreateUserAsync("intake");
        await using var other = HostFor(await SignInAsync(colleague));
        var ex = await Assert.ThrowsAsync<DataPortalException>(
            () => other.GetDataPortal<TaskEdit>().PortalFetchAsync(taskId));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
    }

    /// <summary>Linking a team member to someone else's inquiry is refused with the reason, not saved.</summary>
    [TestMethod]
    public async Task LinkingATeamMemberToAnotherUsersInquiryIsRefused()
    {
        var member = await TestData.CreatePersonAsync("Quintessa", Unique("Ormsby"));
        await MakeTeamMemberAsync(member);
        var recorder = await TestData.CreateUserAsync("intake");
        Guid inquiryId;
        await using (var host = HostFor(await SignInAsync(recorder)))
            inquiryId = (await (await NewInquiryAsync(host)).SaveAsync()).Id;

        var colleague = await TestData.CreateUserAsync("intake");
        await using var other = HostFor(await SignInAsync(colleague));
        var inquiry = await other.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiryId);
        inquiry.SetCallerPerson(member, "Quintessa");
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => inquiry.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        StringAssert.Contains(ex.BusinessException!.Message, "MCM team");
        Assert.IsNull((await other.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiryId)).CallerPersonId);
    }

    [TestMethod]
    public async Task PositionChangesShowInThePersonsHistory()
    {
        var person = await TestData.CreatePersonAsync("Lucasta", Unique("Penhallow"));
        await MakeTeamMemberAsync(person, skill: "Graphic design");
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person);
        Assert.IsTrue(history.Any(h => h.What == "Added position" && h.Field == "Position" && h.NewValue == "Volunteer"));
        Assert.IsTrue(history.Any(h => h.What == "Added skill" && h.Field == "Skill" && h.NewValue == "Graphic design"));
    }

    private static async Task LinkUserAsync(Guid userId, Guid personId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId }));
        await s.CommitAsync();
    }

    /// <summary>TEAM-3 in SQL: the data layer refuses a non-Director's change whatever the business layer does.</summary>
    [TestMethod]
    public async Task TheDataLayerRefusesANonDirectorsChange()
    {
        var person = await TestData.CreatePersonAsync("Melisande", Unique("Crewe"));
        var intake = await TestData.CreateUserAsync("intake");
        var dal = new Mcm.CaseManager.Dal.Postgres.TeamDal(TestDatabase.SessionsFor(intake));
        var types = await dal.ListAffiliationTypesAsync();
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.InsertAffiliationAsync(person,
            new AffiliationData(Guid.Empty, types[0].Id, types[0].Name, true, null, null, null)));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.EnsureCanEditAsync(person));
    }
}
