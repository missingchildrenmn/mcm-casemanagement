using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The cross-case match check (LINK-2) and the Directors' possible-connections review (LINK-3, LINK-6).</summary>
[TestClass]
public sealed class MatchTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static string UniquePhone() => "651-" + Random.Shared.Next(200, 999) + "-" + Random.Shared.Next(1000, 9999);

    /// <summary>A case with <paramref name="person"/> on it as the subject; <paramref name="lead"/> leads it.</summary>
    private static async Task<Guid> CaseWithAsync(Guid person, Guid lead)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(lead));
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = person;
        p.Role = ParticipantRoles.Subject;
        _ = await p.SaveAsync();
        return caseId;
    }

    /// <summary>What a Director's review shows of one pair (read while the Director's host is open).</summary>
    private sealed record Found(Guid Id, string MatchedText, string Status, int CaseCount);

    private static async Task<Found?> FindAsync(Guid director, Guid personA, Guid personB, bool decided = false)
    {
        await using var host = HostFor(await SignInAsync(director));
        var list = await host.GetDataPortal<PossibleConnections>().PortalFetchAsync(decided);
        var m = list.FirstOrDefault(m => (m.PersonA.Id == personA && m.PersonB.Id == personB) || (m.PersonA.Id == personB && m.PersonB.Id == personA));
        return m is null ? null : new Found(m.Id, m.MatchedText, m.Status, m.PersonA.Cases.Count + m.PersonB.Cases.Count);
    }

    private static async Task<int> AlertsAsync(Guid user, Guid candidateId)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        return await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM mcm.alert WHERE user_id = @user AND kind = 'possible_match' AND record_id = @candidateId",
            new { user, candidateId });
    }

    [TestMethod]
    public async Task ASimilarNameWithTheSamePhoneOnAnotherCaseGoesToDirectors()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var leadB = await TestData.CreateUserAsync("case_worker");
        var family = Unique("Matchfam");
        var phone = UniquePhone();
        var a = await TestData.CreatePersonAsync("Jordan", family, phones: [phone]);
        var caseA = await CaseWithAsync(a, leadA);
        // Someone records the "same" person again on another case, with the phone written differently.
        var b = await TestData.CreatePersonAsync("Jordyn", family, phones: ["(" + phone[..3] + ") " + phone[4..]]);
        var caseB = await CaseWithAsync(b, leadB);

        var m = await FindAsync(director, a, b);
        Assert.IsNotNull(m, "The pair is raised (LINK-2).");
        StringAssert.Contains(m.MatchedText, "same phone");
        Assert.IsTrue(m.CaseCount >= 2, "The review shows each person's cases (LINK-3).");
        Assert.AreEqual(1, await AlertsAsync(director, m.Id), "Directors are alerted.");
        Assert.AreEqual(0, await AlertsAsync(leadA, m.Id), "Nobody else is (LINK-2).");
        Assert.AreEqual(0, await AlertsAsync(leadB, m.Id));

        // The review is for Directors only.
        await using (var host = HostFor(await SignInAsync(leadA)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PossibleConnections>().PortalFetchAsync(false));

        // Related cases: one case of each person is linked.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MatchDecisionCommand>().PortalExecuteAsync(m.Id, caseA, caseA, "Synthetic"));
            // Already linked from a case page: the decision is still recorded, with no second link.
            await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
                _ = await host.GetDataPortal<RelatedCaseCommand>().PortalExecuteAsync(caseA,
                    await conn.ExecuteScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseB", new { caseB }) ?? "", "Synthetic");
            _ = await host.GetDataPortal<MatchDecisionCommand>().PortalExecuteAsync(m.Id, caseA, caseB, "Synthetic: same family's phone");
            var links = await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseA);
            Assert.AreEqual(caseB, links.Links.Single().OtherCaseId);
        }
        var decided = await FindAsync(director, a, b, decided: true);
        Assert.AreEqual(MatchDecisions.RelatedCases, decided?.Status);
        Assert.IsNull(await FindAsync(director, a, b), "It isn't waiting any more.");
    }

    [TestMethod]
    public async Task NotTheSamePersonIsRaisedAgainOnlyWhenSomethingNewMatches()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var family = Unique("Notsame");
        var phone = UniquePhone();
        var a = await TestData.CreatePersonAsync("Casey", family, phones: [phone]);
        await CaseWithAsync(a, lead);
        var b = await TestData.CreatePersonAsync("Casey", family, phones: [phone]);
        await CaseWithAsync(b, await TestData.CreateUserAsync("case_worker"));

        var m = await FindAsync(director, a, b);
        Assert.IsNotNull(m);
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<MatchDecisionCommand>().PortalExecuteAsync(m.Id, MatchDecisions.NotSame, "Synthetic: twins");

        // The same phone again changes nothing.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.contact_method SET value = value WHERE person_id = @b", new { b }));
            await s.CommitAsync();
        }
        Assert.IsNull(await FindAsync(director, a, b));

        // A new identifier that matches opens it again, with a new alert.
        var email = Unique("twin") + "@example.org";
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@a, 'email', @email), (@b, 'email', @email)", new { a, b, email }));
            await s.CommitAsync();
        }
        var reopened = await FindAsync(director, a, b);
        Assert.IsNotNull(reopened, "A new match raises it again (LINK-3).");
        StringAssert.Contains(reopened.MatchedText, "same email");
        Assert.AreEqual(2, await AlertsAsync(director, m.Id));

        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<MatchDecisionCommand>().PortalExecuteAsync(m.Id, MatchDecisions.SamePerson, null);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<MatchDecisionCommand>().PortalExecuteAsync(m.Id, MatchDecisions.NotSame, null));
        }
        Assert.AreEqual(MatchDecisions.SamePerson, (await FindAsync(director, a, b, decided: true))?.Status);
    }

    [TestMethod]
    public async Task PeopleOnTheSameCaseOrWithDifferentNamesAreNotRaised()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var phone = UniquePhone();
        // A parent and child share a phone but not a name.
        var parent = await TestData.CreatePersonAsync("Margarethe", Unique("Fam"), phones: [phone]);
        var child = await TestData.CreatePersonAsync("Tobias", Unique("Fam"), phones: [phone]);
        await CaseWithAsync(parent, lead);
        await CaseWithAsync(child, lead);
        Assert.IsNull(await FindAsync(director, parent, child));

        // The same person entered twice on one case is the case team's duplicate, not a connection.
        var family = Unique("Samecase");
        var x = await TestData.CreatePersonAsync("Robin", family, phones: [phone + "1"]);
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            p.PersonId = x;
            p.Role = ParticipantRoles.Subject;
            _ = await p.SaveAsync();
        }
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            // Added to the case before the identifier that matches.
            var y = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.person (given_name, family_name) VALUES ('Robin', @family) RETURNING id", new { family }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseId, @y, 'relative')", new { caseId, y }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@y, 'phone', @p)", new { y, p = phone + "1" }));
            await s.CommitAsync();
            Assert.IsNull(await FindAsync(director, x, y));
            await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
            Assert.AreEqual(0L, await conn.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM mcm.match_candidate WHERE least(person_a, person_b) = least(@x, @y) AND greatest(person_a, person_b) = greatest(@x, @y)",
                new { x, y }), "It isn't raised at all.");
        }

        // A pair raised before the two meet on one case leaves the review, its alerts marked read.
        var family2 = Unique("Laterjoin");
        var phone2 = UniquePhone();
        var first = await TestData.CreatePersonAsync("Avery", family2, phones: [phone2]);
        var second = await TestData.CreatePersonAsync("Avery", family2, phones: [phone2]);
        var raised = await FindAsync(director, first, second);
        Assert.IsNotNull(raised);
        Assert.AreEqual(1, await AlertsAsync(director, raised.Id));
        var together = await CaseWithAsync(first, lead);
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(together);
            p.PersonId = second;
            p.Role = ParticipantRoles.Relative;
            _ = await p.SaveAsync();
        }
        Assert.IsNull(await FindAsync(director, first, second));
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            Assert.AreEqual(0L, await conn.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM mcm.alert WHERE user_id = @director AND record_id = @id AND read_at IS NULL", new { director, id = raised.Id }));
    }

    [TestMethod]
    public async Task TheNightlyRunChecksEveryone()
    {
        var run = new Mcm.CaseManager.Dal.Postgres.NightlyMatchCheck(TestDatabase.AppDataSource, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Mcm.CaseManager.Dal.Postgres.NightlyMatchCheck>.Instance);
        Assert.IsNotNull(await run.RunOnceAsync(CancellationToken.None));

        // 2:30 AM Minnesota time, the next one after now.
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.AreEqual(new DateTimeOffset(2026, 7, 2, 2, 30, 0, TimeSpan.FromHours(-5)), Mcm.CaseManager.Dal.Postgres.NightlyMatchCheck.NextRun(now));
        var early = new DateTimeOffset(2026, 1, 5, 7, 0, 0, TimeSpan.Zero);
        Assert.AreEqual(new DateTimeOffset(2026, 1, 5, 2, 30, 0, TimeSpan.FromHours(-6)), Mcm.CaseManager.Dal.Postgres.NightlyMatchCheck.NextRun(early));
    }
}
