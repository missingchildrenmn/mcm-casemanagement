using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The do-not-disclose flag (PER-8): set on the person, shown wherever the person is, kept through a merge.</summary>
[TestClass]
public sealed class DoNotDiscloseTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var value = await s.Connection.ExecuteScalarAsync<T>(s.Command(sql, args));
        await s.CommitAsync();
        return value!;
    }

    [TestMethod]
    public async Task TheFlagIsSavedWithItsReasonAndShownWithThePerson()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var family = Unique("Hidden");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(worker));

        var person = await host.GetDataPortal<PersonEdit>().PortalCreateAsync();
        person.GivenName = "Sample";
        person.FamilyName = family;
        person.DoNotDisclose = true;
        person.DoNotDiscloseReason = "  Synthetic: asked by phone, not to be found  ";
        person = await person.SaveAsync();
        var id = person.Id;

        var read = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(id);
        Assert.IsTrue(read.DoNotDisclose);
        Assert.AreEqual("Synthetic: asked by phone, not to be found", read.DoNotDiscloseReason);
        Assert.IsTrue((await host.GetDataPortal<PersonSearchList>().PortalFetchAsync(family)).Single().DoNotDisclose);
        Assert.IsTrue((await host.GetDataPortal<PepStatus>().PortalFetchAsync(id)).DoNotDisclose);
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = id;
        p.Role = ParticipantRoles.Subject;
        _ = await p.SaveAsync();
        var onCase = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(onCase.Participants.Single(x => x.PersonId == id).DoNotDisclose);
        // The intake team's case lookup marks the subject.
        var intake = await TestData.CreateUserAsync("intake");
        await using (var intakeHost = HostFor(await SignInAsync(intake)))
            StringAssert.Contains((await intakeHost.GetDataPortal<CaseLookup>().PortalFetchAsync("Sample " + family, string.Empty, false))
                .Single(c => c.Id == caseId).SubjectNames, family + " (do not disclose)");
        // A relationship shows the other person's flag.
        var sibling = await TestData.CreatePersonAsync("Sample", Unique("Sibling"));
        _ = await host.GetDataPortal<RelationshipCommand>().PortalExecuteAsync(sibling, id, Relations.Sibling, (string?)null);
        Assert.IsTrue((await host.GetDataPortal<PersonRelationships>().PortalFetchAsync(sibling)).Relationships.Single().OtherDoNotDisclose);

        // A reason needs the flag: unticking the box means clearing the reason too.
        read.DoNotDisclose = false;
        Assert.IsFalse(read.IsValid);
        read.DoNotDiscloseReason = null;
        Assert.IsTrue(read.IsValid);
        read = await read.SaveAsync();
        Assert.IsTrue(await ScalarAsync<bool>(
            "SELECT NOT do_not_disclose AND do_not_disclose_reason IS NULL FROM mcm.person WHERE id = @id", new { id }));
        Assert.IsFalse((await host.GetDataPortal<PersonSearchList>().PortalFetchAsync(family)).Single().DoNotDisclose);
        // And the table won't hold a reason without the flag.
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ScalarAsync<int>(
            "UPDATE mcm.person SET do_not_disclose_reason = 'x' WHERE id = @id RETURNING 1", new { id }));
    }

    [TestMethod]
    public async Task ATeamMembersFlagIsShownToAllButTheReasonIsForDirectorsAndAMergeKeepsIt()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var family = Unique("Member");
        var member = await TestData.CreatePersonAsync("Sample", family);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
                SELECT @member, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer';
                UPDATE mcm.person SET do_not_disclose = true, do_not_disclose_reason = 'Synthetic: moved away' WHERE id = @member;
                """, new { member }));
            await s.CommitAsync();
        }
        // Everyone who sees a team member's directory contacts sees the flag; the reason belongs to
        // the client side of the record (TEAM-9).
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            Assert.IsTrue((await host.GetDataPortal<PersonSearchList>().PortalFetchAsync(family)).Single().DoNotDisclose);
            var seen = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(member);
            Assert.IsTrue(seen.DoNotDisclose);
            Assert.IsTrue(string.IsNullOrEmpty(seen.DoNotDiscloseReason));
            Assert.IsTrue((await host.GetDataPortal<TeamDirectory>()
                .PortalFetchAsync(Guid.Empty, false, Guid.Empty, family, Guid.Empty)).Single().DoNotDisclose);
        }
        await using (var host = HostFor(await SignInAsync(director)))
            Assert.AreEqual("Synthetic: moved away", (await host.GetDataPortal<PersonEdit>().PortalFetchAsync(member)).DoNotDiscloseReason);

        // PER-6: merging a flagged record into another keeps the protection and both reasons.
        var kept = await TestData.CreatePersonAsync("Sample", Unique("Kept"));
        var merged = await TestData.CreatePersonAsync("Sample", Unique("Merged"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.person SET do_not_disclose = true, do_not_disclose_reason = 'Synthetic: court order' WHERE id = @merged", new { merged }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same adult", (Guid?)null);
            var after = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(kept);
            Assert.IsTrue(after.DoNotDisclose);
            Assert.AreEqual("Synthetic: court order", after.DoNotDiscloseReason);
        }
    }
}
