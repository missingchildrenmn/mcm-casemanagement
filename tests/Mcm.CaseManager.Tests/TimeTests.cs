using Csla;
using Dapper;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Volunteer hours (VOL-1 to VOL-5).</summary>
[TestClass]
public sealed class TimeTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    /// <summary>A user with a role and their own person record, on the team.</summary>
    private static async Task<(Guid User, Guid Person)> VolunteerAsync(string role)
    {
        var user = await TestData.CreateUserAsync(role);
        var person = await TeamPersonAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @person WHERE id = @user", new { person, user }));
        await s.CommitAsync();
        return (user, person);
    }

    private static async Task<Guid> TeamPersonAsync()
    {
        var person = await TestData.CreatePersonAsync("Robin", Unique("Hourly"));
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
            SELECT @person, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer'
            """, new { person }));
        await s.CommitAsync();
        return person;
    }

    private static async Task<Guid> LogAsync(Guid user, Guid person, decimal hours, string type = "Case work",
        DateTime? on = null, DateTime? periodEnd = null)
    {
        await using var host = HostFor(await SignInAsync(user));
        var e = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, Guid.Empty);
        e.Hours = hours;
        e.TimeTypeId = e.Types.Single(t => t.Name == type).Id.ToString();
        if (on is { } d)
            e.WorkedOn = d;
        if (periodEnd is { } end)
        {
            e.IsPeriod = true;
            e.PeriodEnd = end;
        }
        Assert.IsTrue(e.IsValid, string.Join("; ", e.BrokenRulesCollection.Select(r => r.Description)));
        return (await e.SaveAsync()).Id;
    }

    private static async Task<(decimal Total, int Count, bool CanEnter)> SheetAsync(Guid user, Guid person)
    {
        await using var host = HostFor(await SignInAsync(user));
        var sheet = await host.GetDataPortal<TimeSheet>().PortalFetchAsync(person, new DateTime(2000, 1, 1), new DateTime(2100, 1, 1));
        return (sheet.TotalHours, sheet.Entries.Count, sheet.CanEnter);
    }

    [TestMethod]
    public async Task PeopleSeeTheirOwnHoursAndDirectorsSeeEveryones()
    {
        var (worker, workerPerson) = await VolunteerAsync("case_worker");
        var (other, otherPerson) = await VolunteerAsync("intake");
        var director = await TestData.CreateUserAsync("director");

        var first = await LogAsync(worker, workerPerson, 2.5m, "Training");
        _ = await LogAsync(worker, workerPerson, 6m, "Events and outreach", new DateTime(2026, 12, 7), new DateTime(2026, 12, 13));

        // VOL-2: the form starts from the kind of time last logged, today, and nothing else.
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var context = await host.GetDataPortal<TimeLogContext>().PortalFetchAsync();
            Assert.IsTrue(context.CanLog);
            Assert.AreEqual(workerPerson, context.PersonId);
            var next = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(workerPerson, Guid.Empty);
            Assert.AreEqual(next.Types.Single(t => t.Name == "Events and outreach").Id.ToString(), next.TimeTypeId);
            Assert.AreEqual(McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue), next.WorkedOn);
            Assert.IsNull(next.Hours);
            Assert.IsFalse(next.IsValid, "Hours are required.");
        }

        var own = await SheetAsync(worker, workerPerson);
        Assert.AreEqual(8.5m, own.Total);
        Assert.AreEqual(2, own.Count);
        Assert.IsTrue(own.CanEnter);

        // VOL-5: nobody else sees them, enters them or opens one.
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => SheetAsync(other, workerPerson));
        await using (var host = HostFor(await SignInAsync(other)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(first));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(workerPerson, Guid.Empty));
        }
        Assert.AreEqual(0, (await SheetAsync(other, otherPerson)).Count);

        // A Director sees and corrects them; the correction is the Director's, in the change log.
        Assert.AreEqual(8.5m, (await SheetAsync(director, workerPerson)).Total);
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var e = await host.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(first);
            Assert.IsTrue(e.CanChange);
            e.Hours = 3m;
            _ = await e.SaveAsync();
        }
        Assert.AreEqual(9m, (await SheetAsync(worker, workerPerson)).Total);

        // People delete their own entries.
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var e = await host.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(first);
            e.Delete();
            _ = await e.SaveAsync();
        }
        Assert.AreEqual(6m, (await SheetAsync(worker, workerPerson)).Total);

        // Viewing is in the access log.
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND record_type = 'time_entry' AND @workerPerson = ANY(record_ids))",
            new { director, workerPerson }));
    }

    [TestMethod]
    public async Task TheReportTotalsHoursByPersonAndKindWithTheirValue()
    {
        var director = await TestData.CreateUserAsync("director");
        var admin = await TestData.CreateUserAsync("administrator");
        var a = await TeamPersonAsync();
        var b = await TeamPersonAsync();
        // A year nobody else's tests use.
        _ = await LogAsync(director, a, 3m, "Board", new DateTime(2031, 3, 2));
        _ = await LogAsync(director, a, 1.5m, "Training", new DateTime(2031, 3, 9));
        _ = await LogAsync(director, b, 10m, "Events and outreach", new DateTime(2031, 4, 1), new DateTime(2031, 4, 7));
        _ = await LogAsync(director, b, 2m, "Board", new DateTime(2030, 12, 31));

        // VOL-6: the value of an hour, set by the Administrator.
        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var settings = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
            settings.VolunteerHourValue = 0m;
            Assert.IsFalse(settings.IsValid);
            settings.VolunteerHourValue = 33.49m;
            _ = await settings.SaveAsync();
        }
        try
        {
            await using var host = HostFor(await SignInAsync(director));
            var report = await host.GetDataPortal<HoursReport>().PortalFetchAsync(new DateTime(2031, 1, 1), new DateTime(2031, 12, 31), false);
            Assert.AreEqual(14.5m, report.TotalHours);
            Assert.AreEqual(2, report.PeopleCount);
            Assert.AreEqual(33.49m, report.HourValue);
            Assert.AreEqual(485.61m, report.TotalValue);
            var lineA = report.ByPerson.Single(p => p.PersonId == a);
            Assert.AreEqual(4.5m, lineA.Hours);
            Assert.AreEqual("Board 3 · Training 1.5", lineA.Detail);
            Assert.AreEqual(3m, report.ByType.Single(t => t.Label == "Board").Hours, "Only the period's entries.");
            var csv = report.ToCsv();
            StringAssert.StartsWith(csv, "Person,Kind of time,Hours,Entries,\"Value of all hours at $33.49 an hour\"\r\n");
            StringAssert.Contains(csv, "\"All\",\"All\",14.5,3,485.61\r\n");
            StringAssert.Contains(csv, "\"All\",\"Board\",3,1,\r\n", "The value is on the total only.");
            Assert.AreEqual("1 person", report.ByType.Single(t => t.Label == "Training").Detail);
            // Downloading it names people outside the app: the Export permission (ADM-3).
            var ex = await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<HoursReport>().PortalFetchAsync(new DateTime(2031, 1, 1), new DateTime(2031, 12, 31), true));
            Assert.IsInstanceOfType<Csla.Security.SecurityException>(ex.BusinessException);
        }
        finally
        {
            await using var host = HostFor(await SignInAsync(admin));
            var settings = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
            settings.VolunteerHourValue = null;
            _ = await settings.SaveAsync();
        }

        // It names people: Directors only, and logged with whose hours it showed.
        var reporter = await TestData.CreateUserAsync("reporter");
        await using (var host = HostFor(await SignInAsync(reporter)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<HoursReport>().PortalFetchAsync(new DateTime(2031, 1, 1), new DateTime(2031, 12, 31), false));
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'report' AND @a = ANY(record_ids) AND @b = ANY(record_ids))",
            new { director, a, b }));
    }

    [TestMethod]
    public async Task TheTimelineShowsEachYearsHours()
    {
        var (worker, person) = await VolunteerAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        _ = await LogAsync(worker, person, 2m, "Training", new DateTime(2025, 5, 1));
        _ = await LogAsync(worker, person, 1.25m, "Training", new DateTime(2025, 6, 1));
        _ = await LogAsync(worker, person, 4m, "Case work", new DateTime(2026, 1, 5));

        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var own = await host.GetDataPortal<MemberTimeline>().PortalFetchAsync(Guid.Empty);
            var hours = own.Where(e => e.Kind == TimelineKinds.Hours).ToList();
            CollectionAssert.AreEqual(new[] { "Volunteer hours in 2025: 3.25", "Volunteer hours in 2026: 4" }, hours.Select(e => e.What).ToArray(), string.Join(" | ", own.Select(e => $"{e.Kind}:{e.What}")));
            Assert.AreEqual(new DateTime(2025, 12, 31), hours[0].On);
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var full = await host.GetDataPortal<MemberTimeline>().PortalFetchAsync(person);
            Assert.AreEqual(2, full.Count(e => e.Kind == TimelineKinds.Hours));
        }
    }

    [TestMethod]
    public async Task AStaleDeleteIsRefused()
    {
        var (worker, person) = await VolunteerAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var id = await LogAsync(worker, person, 2m);

        await using var workerHost = HostFor(await SignInAsync(worker));
        var stale = await workerHost.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(id);
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var e = await host.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(id);
            e.Hours = 3m;
            _ = await e.SaveAsync();
        }
        stale.Delete();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await stale.SaveAsync());
        Assert.AreEqual(3m, (await SheetAsync(worker, person)).Total, "The Director's correction stays.");
    }

    [TestMethod]
    public async Task DirectorsEnterHoursForTeamMembersWithoutAccounts()
    {
        var director = await TestData.CreateUserAsync("director");
        var board = await TeamPersonAsync();
        var outsider = await TestData.CreatePersonAsync("Casey", Unique("Notteam"));

        var e = await LogAsync(director, board, 3m, "Board");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var again = await host.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(e);
            Assert.IsNotNull(again.EnteredBy);
            Assert.IsFalse(string.IsNullOrEmpty(again.PersonName));
            var people = await host.GetDataPortal<TimePeopleList>().PortalFetchAsync();
            Assert.IsTrue(people.Any(p => p.Id == board));
            Assert.IsFalse(people.Any(p => p.Id == outsider), "Only people who are or were on the team.");
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(outsider, Guid.Empty));
        }

        // The Directors' list is theirs alone.
        var worker = await TestData.CreateUserAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(worker)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<TimePeopleList>().PortalFetchAsync());
    }

    [TestMethod]
    public async Task HoursFitTheDayOrPeriod()
    {
        var (worker, person) = await VolunteerAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        var e = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, Guid.Empty);
        e.TimeTypeId = e.Types.First().Id.ToString();
        e.WorkedOn = new DateTime(2026, 12, 8);

        e.Hours = 0m;
        Assert.IsFalse(e.IsValid);
        e.Hours = 25m;
        Assert.IsFalse(e.IsValid, "A day has 24 hours.");
        e.IsPeriod = true;
        Assert.IsFalse(e.IsValid, "A period needs its end.");
        e.PeriodEnd = new DateTime(2026, 12, 8);
        Assert.IsFalse(e.IsValid, "A period ends after it starts.");
        e.PeriodEnd = new DateTime(2026, 12, 9);
        Assert.IsTrue(e.IsValid, "Two days hold 48 hours.");
        e.Hours = 49m;
        Assert.IsFalse(e.IsValid);
        e.IsPeriod = false;
        e.Hours = 1.25m;
        Assert.IsTrue(e.IsValid);
        _ = await e.SaveAsync();

        // The database holds the same line.
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => conn.ExecuteAsync(
            "UPDATE mcm.time_entry SET hours = 30 WHERE person_id = @person", new { person }));
        Assert.AreEqual("23514", ex.SqlState);
    }

    [TestMethod]
    public async Task AnEntryLinksOnlyToThePersonsOwnCases()
    {
        var (worker, person) = await VolunteerAsync("case_worker");
        var mine = await TestData.CreateCaseAsync();
        var notMine = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(mine, worker, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(worker));
        var e = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, Guid.Empty);
        Assert.IsTrue(e.Cases.Any(c => c.Id == mine));
        Assert.IsFalse(e.Cases.Any(c => c.Id == notMine));
        e.Hours = 2m;
        e.TimeTypeId = e.Types.First().Id.ToString();
        e.CaseId = notMine.ToString();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await e.SaveAsync());

        e = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, Guid.Empty);
        e.Hours = 2m;
        e.TimeTypeId = e.Types.First().Id.ToString();
        e.CaseId = mine.ToString();
        e = await e.SaveAsync();
        var sheet = await host.GetDataPortal<TimeSheet>().PortalFetchAsync(person, new DateTime(2000, 1, 1), new DateTime(2100, 1, 1));
        Assert.AreEqual(mine, sheet.Entries.Single().CaseId);

        // The account is later unlinked from the person: a Director can still correct the entry, case kept.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = NULL WHERE id = @worker", new { worker }));
            await s.CommitAsync();
        }
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var fix = await directorHost.GetDataPortal<TimeEntryEdit>().PortalFetchAsync(e.Id);
        fix.Hours = 3m;
        fix = await fix.SaveAsync();
        Assert.AreEqual(mine.ToString(), fix.CaseId);
    }

    [TestMethod]
    public async Task AnActivityWithADurationIsOfferedOnce()
    {
        var (worker, person) = await VolunteerAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(worker));
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.CaseActivityTypes);
        var a = await host.GetDataPortal<ActivityEdit>().PortalCreateForCaseAsync(RecordRef.Case, caseId);
        a.TypeId = types.First().Id;
        a.Narrative = "Synthetic: a search afternoon.";
        a.DurationMinutes = 90;
        a = await a.SaveAsync();

        // VOL-4: offered to the one who recorded it, with its hours, date and case.
        Assert.AreEqual(1.5m, (await host.GetDataPortal<ActivityTimeOffer>().PortalFetchAsync(a.Id)).Hours);
        var e = await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, a.Id);
        Assert.AreEqual(1.5m, e.Hours);
        Assert.AreEqual(caseId.ToString(), e.CaseId);
        Assert.AreEqual(a.Id, e.ActivityId);
        e.TimeTypeId = e.Types.Single(t => t.Name == "Case work").Id.ToString();
        e = await e.SaveAsync();

        // Logged: not offered again, and not twice.
        Assert.IsNull((await host.GetDataPortal<ActivityTimeOffer>().PortalFetchAsync(a.Id)).Hours);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<TimeEntryEdit>().PortalCreateAsync(person, a.Id));

        // Nobody else is offered someone's activity.
        var (other, _) = await VolunteerAsync("case_worker");
        await TestData.AssignAsync(caseId, other, "edit");
        await using var otherHost = HostFor(await SignInAsync(other));
        var b = await otherHost.GetDataPortal<ActivityEdit>().PortalCreateForCaseAsync(RecordRef.Case, caseId);
        b.TypeId = types.First().Id;
        b.Narrative = "Synthetic: a short call.";
        b.DurationMinutes = 15;
        b = await b.SaveAsync();
        Assert.IsNull((await host.GetDataPortal<ActivityTimeOffer>().PortalFetchAsync(b.Id)).Hours);
        Assert.AreEqual(0.25m, (await otherHost.GetDataPortal<ActivityTimeOffer>().PortalFetchAsync(b.Id)).Hours);
    }
}
