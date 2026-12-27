using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Case participants (CASE-4), adult or minor (CASE-18), the missing-person profile (CASE-5),
/// external references (CASE-6), the "linked to another case" notice (HOME-3) and the
/// participant rules of TEAM-7 and TEAM-11.
/// </summary>
[TestClass]
public sealed class ParticipantTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task LinkUserAsync(Guid userId, Guid personId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId }));
        await s.CommitAsync();
    }

    private static async Task SetMissingSinceAsync(Guid caseId, DateOnly missingSince)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.case_file SET missing_since = @missingSince WHERE id = @caseId", new { caseId, missingSince }));
        await s.CommitAsync();
    }

    private static async Task<CaseParticipantEdit> AddAsync(CslaTestHost host, Guid caseId, Guid personId, string role)
    {
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = personId;
        p.Role = role;
        return await p.SaveAsync();
    }

    [TestMethod]
    [DataRow("2010-06-15", null, "2026-06-14", AgeGroups.Minor)]
    [DataRow("2008-06-15", null, "2026-06-14", AgeGroups.Minor)]
    [DataRow("2008-06-15", null, "2026-06-15", AgeGroups.Adult)]
    [DataRow("2008-02-29", null, "2026-02-28", AgeGroups.Minor)]
    [DataRow("2008-02-29", null, "2026-03-01", AgeGroups.Adult)]
    [DataRow(null, 2000, "2026-01-01", AgeGroups.Adult)]
    [DataRow(null, 2010, "2026-01-01", AgeGroups.Minor)]
    [DataRow(null, 2008, "2026-01-01", null)]
    [DataRow(null, null, "2026-01-01", null)]
    public void AdultOrMinorIsWorkedOutAsOfTheDayTheyWentMissing(string? birthDate, int? birthYear, string onDate, string? expected)
    {
        var born = birthDate is null ? (DateOnly?)null : DateOnly.Parse(birthDate, System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreEqual(expected, AgeGroupRules.WorkOut(born, birthYear, DateOnly.Parse(onDate, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [TestMethod]
    public async Task EditorsAddPeopleWithRolesAndTheCaseShowsThem()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        await SetMissingSinceAsync(caseId, new DateOnly(2026, 3, 1));
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Subject"), birthDate: new DateTime(2000, 1, 1));
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Parent"));
        var detective = await TestData.CreatePersonAsync("Sample", Unique("Detective"));

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            await AddAsync(host, caseId, subject, ParticipantRoles.Subject);
            await AddAsync(host, caseId, parent, ParticipantRoles.ParentGuardian);
            // A law-enforcement contact is a tip contact unless turned off (CASE-31).
            var le = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            le.PersonId = detective;
            le.Role = ParticipantRoles.LawEnforcement;
            Assert.IsTrue(le.IsTipContact);
            le.Role = ParticipantRoles.Friend;
            Assert.IsFalse(le.IsTipContact, "While adding, the box follows the role.");
            le.Role = ParticipantRoles.LawEnforcement;
            le = await le.SaveAsync();
            // The same role twice is refused.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await AddAsync(host, caseId, parent, ParticipantRoles.ParentGuardian));

            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.HasCount(3, c.Participants);
            var s = c.Participants.Subjects.Single();
            Assert.AreEqual(subject, s.PersonId);
            Assert.AreEqual(AgeGroups.Adult, s.AgeGroup);
            Assert.IsTrue(c.AdultNeedsConsent, "The adult notice shows until a form is on file (CASE-21).");
            Assert.IsTrue(c.Participants.Single(p => p.PersonId == detective).IsTipContact);
        }

        // Read-only access can't add anyone.
        await using (var host = HostFor(await SignInAsync(reader)))
        {
            Assert.HasCount(3, (await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId)).Participants);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await AddAsync(host, caseId, detective, ParticipantRoles.Other));
        }
    }

    [TestMethod]
    public async Task AdultOrMinorIsSetByHandOnlyWhenItCantBeWorkedOut()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var unknownAge = await TestData.CreatePersonAsync("Sample", Unique("Unknown"));
        var knownAge = await TestData.CreatePersonAsync("Sample", Unique("Known"), birthDate: new DateTime(2015, 5, 5));
        await using var host = HostFor(await SignInAsync(editor));
        var a = await AddAsync(host, caseId, unknownAge, ParticipantRoles.Subject);
        var b = await AddAsync(host, caseId, knownAge, ParticipantRoles.Subject);

        var dal = new Mcm.CaseManager.Dal.Postgres.CaseParticipantDal(TestDatabase.SessionsFor(editor));
        a = await host.GetDataPortal<CaseParticipantEdit>().PortalFetchAsync(caseId, a.Id);
        Assert.IsTrue(a.CanSetAgeGroup);
        a.AgeGroup = AgeGroups.Adult;
        Assert.IsFalse(a.IsSavable, "Needs a reason.");
        a.AgeGroupReason = "Family says they are in their thirties.";
        a = await a.SaveAsync();

        b = await host.GetDataPortal<CaseParticipantEdit>().PortalFetchAsync(caseId, b.Id);
        Assert.AreEqual(AgeGroups.Minor, b.WorkedOutAgeGroup);
        b.AgeGroup = AgeGroups.Adult;
        b.AgeGroupReason = "x";
        Assert.IsFalse(b.IsSavable, "Worked out from the birth date.");

        // Changing the subject to another role drops the hand-set value without blocking the save.
        a = await host.GetDataPortal<CaseParticipantEdit>().PortalFetchAsync(caseId, a.Id);
        Assert.AreEqual(AgeGroups.Adult, a.AgeGroup);
        a.Role = ParticipantRoles.Relative;
        Assert.IsTrue(a.IsSavable);
        a.Role = ParticipantRoles.Subject;

        // A role they already hold is refused with a message, not a database error.
        var other = await AddAsync(host, caseId, unknownAge, ParticipantRoles.Relative);
        other.Role = ParticipantRoles.Subject;
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await other.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        var handSet = c.Participants.Single(p => p.PersonId == unknownAge && p.IsSubject);
        Assert.AreEqual(AgeGroups.Adult, handSet.AgeGroup);
        Assert.IsTrue(handSet.AgeGroupSetByHand);
        Assert.AreEqual(AgeGroups.Minor, c.Participants.Single(p => p.PersonId == knownAge).AgeGroup);
        // Nor a hand-set value once the age can be worked out.
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.UpdateAsync(new CaseParticipantUpdate(
            b.Id, caseId, knownAge, ParticipantRoles.Subject, null, null, null, false, AgeGroups.Adult, "x", b.Version)));

        // The data layer refuses a hand-set value for someone who isn't a subject.
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.AddAsync(new CaseParticipantUpdate(
            Guid.Empty, caseId, unknownAge, ParticipantRoles.Relative, null, null, null, false, AgeGroups.Adult, "x", 0)));
    }

    [TestMethod]
    public async Task TheProfileBelongsToTheSubjectAndOnlyEditorsChangeIt()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        var secondCase = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(secondCase, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Missing"));
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Parent"));
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            await AddAsync(host, caseId, subject, ParticipantRoles.Subject);
            await AddAsync(host, caseId, parent, ParticipantRoles.ParentGuardian);
            await AddAsync(host, secondCase, subject, ParticipantRoles.Subject);

            var profile = await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(caseId, subject);
            Assert.IsNull(profile.ProfileId);
            Assert.IsTrue(profile.CanEdit);
            profile.Details.Height = "5 ft 2 in";
            profile.Details.LastSeenLocation = "Example Park";
            profile = await profile.SaveAsync();
            Assert.IsNotNull(profile.ProfileId);
            profile.Details.Eyes = "brown";
            profile = await profile.SaveAsync();

            // Another case about the same person starts from the description, not the last-seen details.
            var again = await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(secondCase, subject);
            Assert.IsTrue(again.FromEarlierCase);
            Assert.IsNull(again.ProfileId);
            Assert.AreEqual("5 ft 2 in", again.Details.Height);
            Assert.AreEqual("brown", again.Details.Eyes);
            Assert.IsNull(again.Details.LastSeenLocation);
            again.KeepEarlierDescription();
            again.Details.LastSeenLocation = "A bus stop";
            again = await again.SaveAsync();
            var first = await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(caseId, subject);
            Assert.AreEqual("Example Park", first.Details.LastSeenLocation, "Each case keeps its own last-seen details.");

            // Only subjects have a profile.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(caseId, parent));
        }
        await using (var host = HostFor(await SignInAsync(reader)))
        {
            var profile = await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(caseId, subject);
            Assert.IsFalse(profile.CanEdit);
            profile.Details.Build = "slim";
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await profile.SaveAsync());
        }
    }

    [TestMethod]
    public async Task ExternalReferencesAreKeptOnTheCase()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(editor));
        var r = await host.GetDataPortal<ExternalReferenceEdit>().PortalCreateAsync(caseId);
        Assert.AreEqual(ExternalReferenceKinds.LawEnforcement, r.Kind);
        Assert.IsFalse(r.IsSavable, "Needs the number.");
        r.ReferenceNumber = "  CR-26-1234 ";
        r.Agency = "Example County Sheriff";
        r = await r.SaveAsync();
        var ncic = await host.GetDataPortal<ExternalReferenceEdit>().PortalCreateAsync(caseId);
        ncic.Kind = ExternalReferenceKinds.Ncic;
        ncic.ReferenceNumber = "M123456789";
        ncic = await ncic.SaveAsync();

        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        CollectionAssert.AreEqual(new[] { "CR-26-1234", "M123456789" }, c.References.Select(x => x.ReferenceNumber).ToArray());

        r = await host.GetDataPortal<ExternalReferenceEdit>().PortalFetchAsync(caseId, r.Id);
        r.Notes = "Detective's direct line on the report.";
        r = await r.SaveAsync();
        await host.GetDataPortal<RemoveExternalReferenceCommand>().PortalExecuteAsync(caseId, ncic.Id);
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual("Detective's direct line on the report.", c.References.Single().Notes);
    }

    [TestMethod]
    public async Task AcceptingAnIntakeBringsTheSubjectCallerAndPoliceNumber()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Child"));
        var caller = await TestData.CreatePersonAsync("Sample", Unique("Caller"));
        Guid inquiryId;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            inquiryId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request')
                INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, caller_person_id, police_agency, police_case_number)
                SELECT @number, now(), t.id, t.id, @intakeUser, @caller, 'Example Police', 'EX-26-555' FROM t
                RETURNING id
                """, new { number = Unique("T-I-"), intakeUser, caller }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.inquiry_help_request (inquiry_id, subject_person_id) VALUES (@inquiryId, @subject)", new { inquiryId, subject }));
            await s.CommitAsync();
        }
        Guid caseId;
        await using (var host = HostFor(await SignInAsync(intakeUser)))
        {
            var intake = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);
            intake.Reason = "Meets the criteria.";
            intake.OpeningCategoryId = (await host.GetDataPortal<CategoryChoiceList>().PortalFetchAsync())[0].Id;
            caseId = (await intake.SaveAsync()).CaseId!.Value;
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.AreEqual(subject, c.Participants.Subjects.Single().PersonId);
            Assert.AreEqual(ParticipantRoles.ReportingParty, c.Participants.Single(p => p.PersonId == caller).Role);
            var reference = c.References.Single();
            Assert.AreEqual(ExternalReferenceKinds.LawEnforcement, reference.Kind);
            Assert.AreEqual("EX-26-555", reference.ReferenceNumber);
            Assert.AreEqual("Example Police", reference.Agency);
        }
    }

    [TestMethod]
    public async Task APersonsPageNamesOnlyTheCasesTheUserMaySee()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var seen = await TestData.CreateCaseAsync();
        var unseen = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(seen, worker, "edit", lead: true);
        var person = await TestData.CreatePersonAsync("Sample", Unique("Repeat"));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await AddAsync(host, seen, person, ParticipantRoles.ReportingParty);
            await AddAsync(host, unseen, person, ParticipantRoles.Relative);
            var all = await host.GetDataPortal<PersonCases>().PortalFetchAsync(person);
            Assert.HasCount(2, all.Cases);
            Assert.AreEqual(0, all.OtherCount);
        }
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var mine = await host.GetDataPortal<PersonCases>().PortalFetchAsync(person);
            Assert.AreEqual(seen, mine.Cases.Single().CaseId);
            Assert.AreEqual(1, mine.OtherCount, "HOME-3: linked to 1 other case.");
        }

        // Never for MCM's own people (TEAM-9): nothing, not even the count.
        var member = await TestData.CreatePersonAsync("Sample", Unique("Volunteer"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
                SELECT @member, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer'
                """, new { member }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
            await AddAsync(host, unseen, member, ParticipantRoles.Relative);
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var none = await host.GetDataPortal<PersonCases>().PortalFetchAsync(member);
            Assert.IsEmpty(none.Cases);
            Assert.AreEqual(0, none.OtherCount);
        }
    }

    [TestMethod]
    public async Task ParticipantsDontSeeTheirOwnCaseUnlessAssignedAndAssigningThemWarns()
    {
        var director = await TestData.CreateUserAsync("director");
        var otherDirector = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var directorPerson = await TestData.CreatePersonAsync("Sample", Unique("Director"));
        var workerPerson = await TestData.CreatePersonAsync("Sample", Unique("Worker"));
        await LinkUserAsync(otherDirector, directorPerson);
        await LinkUserAsync(worker, workerPerson);
        var caseId = await TestData.CreateCaseAsync();
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await AddAsync(host, caseId, directorPerson, ParticipantRoles.Relative);
            await AddAsync(host, caseId, workerPerson, ParticipantRoles.Friend);
            // TEAM-7: the Director sees the conflict when assigning, and can still assign.
            var candidates = await host.GetDataPortal<AssignmentCandidateList>().PortalFetchAsync(caseId);
            StringAssert.Contains(candidates.Single(x => x.UserId == worker).Warnings, "Takes part in this case: friend.");
        }

        // TEAM-11: a Director who is part of the case doesn't see it.
        await using (var host = HostFor(await SignInAsync(otherDirector)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId));

        // A case worker can't add someone who uses the app, nor one of MCM's own people.
        var editor = await TestData.CreateUserAsync("case_worker");
        await TestData.AssignAsync(caseId, editor, "edit");
        var colleague = await TestData.CreateUserAsync("case_worker");
        var colleaguePerson = await TestData.CreatePersonAsync("Sample", Unique("Colleague"));
        await LinkUserAsync(colleague, colleaguePerson);
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await AddAsync(host, caseId, colleaguePerson, ParticipantRoles.Other));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }

        // Unless a Director assigns them.
        await TestData.AssignAsync(caseId, otherDirector, "read");
        await using (var host = HostFor(await SignInAsync(otherDirector)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsFalse(c.CanEdit, "Read-only assignment; being a Director doesn't override it here.");
            Assert.IsFalse(c.IsDirector, "They don't manage the assignments of their own case.");
            var own = c.Assignments.Single(a => a.UserId == otherDirector).Id;
            await Assert.ThrowsExactlyAsync<DataPortalException>(
                async () => await host.GetDataPortal<SetAssignmentAccessCommand>().PortalExecuteAsync(caseId, own, CaseAccess.Edit));
        }
    }
}
