using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Previously encountered persons: designation, the shared file, alerts and the flag (PEP-1, PEP-2, PEP-5 to PEP-7, PEP-9, PEP-10).</summary>
[TestClass]
public sealed class PepTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<Guid> CaseWithAsync(Guid person, Guid lead, string role = ParticipantRoles.Other)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(lead));
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = person;
        p.Role = role;
        _ = await p.SaveAsync();
        return caseId;
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        return (await conn.ExecuteScalarAsync<T>(sql, args))!;
    }

    private static async Task DesignateAsync(Guid director, Guid person, bool designate = true)
    {
        await using var host = HostFor(await SignInAsync(director));
        _ = await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(person, designate, "Synthetic: earlier incident");
    }

    /// <summary>What a user's file view shows, read while their host is open.</summary>
    private sealed record FileView(bool Full, string[] Cases, bool[] CanOpen, string? Reason);

    private static async Task<FileView?> FileAsync(Guid user, Guid person)
    {
        await using var host = HostFor(await SignInAsync(user));
        try
        {
            var f = await host.GetDataPortal<PepFile>().PortalFetchAsync(person);
            return new FileView(f.Full, [.. f.Cases.Select(c => c.Number)], [.. f.Cases.Select(c => c.CanOpen)], f.Designations.FirstOrDefault()?.Reason);
        }
        catch (DataPortalException ex) when (ex.BusinessException is RecordNotFoundException)
        {
            return null;
        }
    }

    private static async Task<bool> FlagAsync(Guid user, Guid person)
    {
        await using var host = HostFor(await SignInAsync(user));
        return (await host.GetDataPortal<PepStatus>().PortalFetchAsync(person)).IsPep;
    }

    private static async Task<string[]> PepAlertsAsync(Guid user)
    {
        await using var host = HostFor(await SignInAsync(user));
        var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
        return [.. alerts.Where(a => a.Kind == AlertKinds.PepLinked).Select(a => a.Text)];
    }

    [TestMethod]
    public async Task TheFileIsForDirectorsAndTheTeamsOfLinkedCases()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var leadB = await TestData.CreateUserAsync("case_worker");
        var other = await TestData.CreateUserAsync("case_worker");
        var intake = await TestData.CreateUserAsync("intake");
        var family = Unique("Pepfam");
        var pep = await TestData.CreatePersonAsync("Dorian", family);
        var caseA = await CaseWithAsync(pep, leadA);
        var caseB = await CaseWithAsync(pep, leadB);
        var numberA = await ScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseA", new { caseA });
        var numberB = await ScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseB", new { caseB });

        // Workers can't designate.
        await using (var host = HostFor(await SignInAsync(leadA)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(pep, true, "Synthetic"));
        Assert.IsNull(await FileAsync(director, pep), "No file before a designation.");

        await DesignateAsync(director, pep);

        var full = await FileAsync(director, pep);
        Assert.IsNotNull(full);
        Assert.IsTrue(full.Full);
        Assert.AreEqual("Synthetic: earlier incident", full.Reason);

        // PEP-6: the lead of case A sees both cases' numbers, can open only their own, and not the reason.
        var shared = await FileAsync(leadA, pep);
        Assert.IsNotNull(shared);
        Assert.IsFalse(shared.Full);
        CollectionAssert.AreEquivalent(new[] { numberA, numberB }, shared.Cases);
        Assert.IsTrue(shared.CanOpen[Array.IndexOf(shared.Cases, numberA)]);
        Assert.IsFalse(shared.CanOpen[Array.IndexOf(shared.Cases, numberB)]);
        Assert.IsNull(shared.Reason);
        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @leadA AND action = 'view' AND detail = 'pep file' AND @pep = ANY(record_ids)",
            new { leadA, pep }), "PEP-9: the view is logged against the person.");

        // Others: no file; the intake team and other workers see the flag only.
        Assert.IsNull(await FileAsync(other, pep));
        Assert.IsNull(await FileAsync(intake, pep));
        Assert.IsTrue(await FlagAsync(intake, pep));
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var found = await host.GetDataPortal<PersonSearchList>().PortalFetchAsync("Dorian " + family);
            Assert.IsTrue(found.Single(p => p.Id == pep).IsPep, "PEP-7: search shows the flag.");
        }

        // PEP-10: never to the person themself.
        var self = await TestData.CreateUserAsync("case_worker");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @pep WHERE id = @self", new { pep, self }));
            await TestData.AssignAsync(caseA, self);
            await s.CommitAsync();
        }
        Assert.IsNull(await FileAsync(self, pep));

        // Closing keeps the file for the Directors; the flag goes.
        await DesignateAsync(director, pep, designate: false);
        Assert.IsFalse(await FlagAsync(intake, pep));
        Assert.IsNotNull(await FileAsync(director, pep));
        Assert.IsNull(await FileAsync(leadA, pep), "A closed designation's file is for the Directors.");
    }

    /// <summary>A user's list of PEP files: (person, designated, cases, records, inquiries), or null when refused.</summary>
    private static async Task<(Guid Person, bool IsOpen, int Cases, int Records, int Inquiries)[]?> ListAsync(Guid user)
    {
        await using var host = HostFor(await SignInAsync(user));
        try
        {
            var list = await host.GetDataPortal<PepList>().PortalFetchAsync();
            return [.. list.Select(p => (p.PersonId, p.IsOpen, p.Cases, p.Records, p.Inquiries))];
        }
        catch (Csla.Security.SecurityException)
        {
            return null;
        }
    }

    [TestMethod]
    public async Task ThePepListAndTimelineShowOnlyWhatTheFileShows()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var leadB = await TestData.CreateUserAsync("case_worker");
        var other = await TestData.CreateUserAsync("case_worker");
        var reporter = await TestData.CreateUserAsync("reporter");
        var pep = await TestData.CreatePersonAsync("Marlow", Unique("Peplist"));
        var caseA = await CaseWithAsync(pep, leadA);
        _ = await CaseWithAsync(pep, leadB);
        await DesignateAsync(director, pep);
        var numberA = await ScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseA", new { caseA });

        var forDirector = (await ListAsync(director))!.Single(p => p.Person == pep);
        Assert.AreEqual((true, 2, 0, 0), (forDirector.IsOpen, forDirector.Cases, forDirector.Records, forDirector.Inquiries));
        Assert.AreEqual(2, (await ListAsync(leadA))!.Single(p => p.Person == pep).Cases, "PEP-6: the lead sees both case numbers.");
        Assert.IsFalse((await ListAsync(other))!.Any(p => p.Person == pep), "Not on a linked case: not listed.");
        Assert.IsNull(await ListAsync(reporter), "Reporters don't get the list.");
        Assert.AreEqual(1, await ScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @leadA AND action = 'search' AND detail = 'pep list' AND @pep = ANY(record_ids)",
            new { leadA, pep }), "PEP-9: the list is logged, naming the person.");

        // A closing and reopening of case A, on the timeline as two lines.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.case_status_history (case_id, from_status, to_status, changed_at)
                VALUES (@caseA, 'open', 'closed', now() - interval '2 days'), (@caseA, 'closed', 'open', now() - interval '1 day')
                """, new { caseA }));
            await s.CommitAsync();
        }

        // PEP-8: the combined timeline, from what the file shows.
        await using (var host = HostFor(await SignInAsync(leadA)))
        {
            var file = await host.GetDataPortal<PepFile>().PortalFetchAsync(pep);
            var timeline = PepTimeline.Build(file, [], []);
            Assert.IsTrue(timeline.Any(e => e.What == "Designated a PEP"));
            Assert.AreEqual($"cases/{caseA}", timeline.Single(e => e.What == $"Case {numberA} opened").Href);
            Assert.AreEqual(1, timeline.Count(e => e.What.StartsWith("Case ", StringComparison.Ordinal) && e.Href is null), "The other case shows, with no link.");
            Assert.IsTrue(timeline.SequenceEqual(timeline.OrderByDescending(e => e.On)), "Newest first.");
            Assert.AreEqual(1, timeline.Count(e => e.What == $"Case {numberA} closed"));
            Assert.AreEqual(1, timeline.Count(e => e.What == $"Case {numberA} reopened"));
        }

        // Closed: still on the Directors' list, off the worker's.
        await DesignateAsync(director, pep, designate: false);
        Assert.IsFalse((await ListAsync(director))!.Single(p => p.Person == pep).IsOpen);
        Assert.IsFalse((await ListAsync(leadA))!.Any(p => p.Person == pep));
    }

    [TestMethod]
    public async Task SomeoneAssignedLaterIsToldToo()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var later = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Sloane", Unique("Laterfam"));
        var caseA = await CaseWithAsync(pep, leadA);
        await DesignateAsync(director, pep);
        await TestData.AssignAsync(caseA, later);
        var alerts = await PepAlertsAsync(later);
        Assert.AreEqual(1, alerts.Length, "PEP-5: a newly assigned worker learns the PEP is on their case.");
    }

    [TestMethod]
    public async Task AMergeThatBringsCasesToAPepIsToldOnce()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadC = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Arden", Unique("Mergefam"));
        var duplicate = await TestData.CreatePersonAsync("Arden", Unique("Mergefam"));
        await DesignateAsync(director, pep);
        // The duplicate is on case C twice; the PEP record isn't on it.
        var caseC = await CaseWithAsync(duplicate, leadC);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseC, @duplicate, 'relative')", new { caseC, duplicate }));
            await s.CommitAsync();
        }
        Assert.AreEqual(0, (await PepAlertsAsync(leadC)).Length);

        // The PEP's record is the one merged away: its designation moves to the kept record.
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(duplicate, pep, "Synthetic: same person", (Guid?)null);

        Assert.AreEqual(1, (await PepAlertsAsync(leadC)).Length, "C's team learns a PEP is on their case, once.");
        Assert.AreEqual(1, (await PepAlertsAsync(director)).Length);
        Assert.IsTrue(await ScalarAsync<bool>("SELECT mcm.is_pep(@duplicate)", new { duplicate }));
    }

    [TestMethod]
    public async Task APepTurningUpAgainAlertsTheTeamsAndTheDirectors()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var leadC = await TestData.CreateUserAsync("case_worker");
        var bystander = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Marlo", Unique("Alertfam"));
        var caseA = await CaseWithAsync(pep, leadA);
        await DesignateAsync(director, pep);
        var numberA = await ScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseA", new { caseA });

        var caseC = await CaseWithAsync(pep, leadC);
        var numberC = await ScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseC", new { caseC });

        var forC = await PepAlertsAsync(leadC);
        Assert.AreEqual(1, forC.Length, "The new case's team is told.");
        StringAssert.Contains(forC[0], "case " + numberC);
        StringAssert.Contains(forC[0], "their other cases: " + numberA, "PEP-5: naming the person's other cases.");
        Assert.AreEqual(1, (await PepAlertsAsync(leadA)).Length, "The lead of the person's other open case is told.");
        Assert.AreEqual(1, (await PepAlertsAsync(director)).Length);
        Assert.AreEqual(0, (await PepAlertsAsync(bystander)).Length);

        // Before the designation nothing was raised.
        Assert.AreEqual(1, await ScalarAsync<int>("SELECT count(*) FROM mcm.pep_link WHERE person_id = @pep", new { pep }));
    }

    [TestMethod]
    public async Task APepWhoIsAProtectedSourceIsNamedToTheDirectorsAlone()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Rory", Unique("Sourcefam"));
        await CaseWithAsync(pep, leadA);
        await DesignateAsync(director, pep);

        // A tip from the PEP, saved as a protected source in the same transaction (as the app saves it).
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            var tip = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip')
                INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, caller_person_id)
                SELECT @number, now(), t.id, t.id, @pep FROM t RETURNING id
                """, new { number = "T-P-" + Guid.NewGuid().ToString("N")[..12], pep }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.inquiry_tip (inquiry_id, source_protected) VALUES (@tip, true)", new { tip }));
            await s.CommitAsync();
        }

        Assert.AreEqual(1, (await PepAlertsAsync(director)).Length);
        Assert.AreEqual(0, (await PepAlertsAsync(leadA)).Length, "TIP-2: the lead of the PEP's other case isn't told who the source is.");
    }

    [TestMethod]
    public async Task AnyoneOnACaseCanAskTheDirectors()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var stranger = await TestData.CreateUserAsync("case_worker");
        var person = await TestData.CreatePersonAsync("Quinn", Unique("Askfam"));
        var caseId = await CaseWithAsync(person, lead);

        await using (var host = HostFor(await SignInAsync(stranger)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepRequestCommand>().PortalExecuteAsync(person, caseId, "Synthetic"));
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var status = await host.GetDataPortal<PepStatus>().PortalFetchAsync(person);
            Assert.IsFalse(status.CanDesignate);
            Assert.AreEqual(caseId, status.RequestCases.Single().CaseId);
            _ = await host.GetDataPortal<PepRequestCommand>().PortalExecuteAsync(person, caseId, "Synthetic: seen at two scenes");
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
            var alert = alerts.Single(a => a.Kind == AlertKinds.PepRequest && a.PersonId == person);
            StringAssert.Contains(alert.Text, "Quinn");
        }
    }

    [TestMethod]
    public async Task MergingTwoDesignatedRecordsKeepsOneOpenDesignation()
    {
        var director = await TestData.CreateUserAsync("director");
        var kept = await TestData.CreatePersonAsync("Ellis", Unique("Mergepep"));
        var merged = await TestData.CreatePersonAsync("Ellis", Unique("Mergepep"));
        await DesignateAsync(director, kept);
        await DesignateAsync(director, merged);
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(kept, merged, "Synthetic: same person", (Guid?)null);
        Assert.AreEqual(1, await ScalarAsync<int>("SELECT count(*) FROM mcm.pep WHERE person_id = @kept AND closed_at IS NULL", new { kept }));
        Assert.AreEqual(2, await ScalarAsync<int>("SELECT count(*) FROM mcm.pep WHERE person_id = @kept", new { kept }));
    }
}
