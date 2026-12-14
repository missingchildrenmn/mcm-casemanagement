using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The quarterly access review (AUD-5) and the access changes it lists (ADM-10).</summary>
[TestClass]
public sealed class AccessReviewTests
{
    private static DateTime Today => McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);

    [TestMethod]
    public async Task TheReviewShowsAccessAssignmentsAndChanges()
    {
        var director = await TestData.CreateUserAsync("director");
        var admin = await TestData.CreateUserAsync("administrator");
        var worker = await TestData.CreateUserAsync("case_worker");
        var leaver = await TestData.CreateUserAsync("intake");
        var open = await TestData.CreateCaseAsync();
        var closed = await TestData.CreateCaseAsync("closed");
        await TestData.AssignAsync(open, worker, lead: true);
        await TestData.AssignAsync(closed, worker, access: "read");
        await TestData.AssignAsync(open, leaver, access: "read");

        // The Administrator gives the worker the Export permission, then disables the leaver.
        await using (var s = await TestDatabase.SessionsFor(admin).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@worker, 'export')", new { worker }));
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.app_user SET status = 'disabled' WHERE id = @leaver", new { leaver }));
            await s.CommitAsync();
        }

        await using var host = HostFor(await SignInAsync(director));
        var review = await host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, false);

        var w = review.Users.Single(u => u.Id == worker);
        Assert.AreEqual("Case worker, Export permission", w.RoleNames);
        var openNumber = await NumberAsync(open);
        var closedNumber = await NumberAsync(closed);
        StringAssert.Contains(w.Cases, $"{openNumber} (lead)");
        StringAssert.Contains(w.Cases, $"{closedNumber} (read only, closed)");
        // Test users have no sign-in account and have never signed in.
        StringAssert.Contains(w.Concerns, "No sign-in account");
        StringAssert.Contains(w.Concerns, "Never signed in");
        var l = review.Users.Single(u => u.Id == leaver);
        Assert.IsFalse(l.IsActive);
        Assert.AreEqual("Disabled, but still assigned to cases", l.Concerns);

        var changes = review.Changes.Where(c => c.UserId == worker || c.UserId == leaver).ToList();
        var adminName = review.Users.Single(u => u.Id == admin).Name;
        Assert.IsTrue(changes.Any(c => c.UserId == worker && c.What == "Given Export permission" && c.By == adminName));
        Assert.IsTrue(changes.Any(c => c.UserId == leaver && c.What == "Disabled" && c.By == adminName));
        Assert.IsTrue(changes.Any(c => c.UserId == worker && c.What == "User added"));
        Assert.IsFalse(changes.Any(c => c.What == "Second step reset"), "Assignments and other updates aren't access changes.");

        var csv = review.ToCsv();
        StringAssert.StartsWith(csv, "User,Status,Roles and permissions,");
        StringAssert.Contains(csv, "\"Case worker, Export permission\"");
        StringAssert.Contains(csv, "\r\nWhen,Whose access,What,Changed by\r\n");
        StringAssert.Contains(csv, $"\"Given Export permission\",\"{adminName}\"");
        Assert.AreEqual("Added an authenticator app", AccessChangeInfo.Describe("second-step-added", "authenticator_app"));
        var onlyExport = new Mcm.CaseManager.Dal.AccessReviewUserData(Guid.NewGuid(), "x", true, ["export"], ["google"], true, false,
            DateTimeOffset.UtcNow, 1, [], 0);
        Assert.AreEqual("No roles", string.Join("; ", AccessReviewUserInfo.ConcernsFor(onlyExport, DateTimeOffset.UtcNow)));
        // Logged as a report naming the cases it listed.
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        Assert.IsTrue(await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'report' AND @open = ANY(record_ids) AND detail LIKE 'access review %')",
            new { director, open }));
    }

    [TestMethod]
    public async Task AResetIsListedOnceEvenWhenSetupWasStillOpen()
    {
        var director = await TestData.CreateUserAsync("director");
        var admin = await TestData.CreateUserAsync("administrator");
        var user = await TestData.CreateUserAsync("intake");
        // Test users start with setup open; the Administrator's reset then changes no column,
        // and the Directors' alerts (one each) are what records it.
        await using (var s = await TestDatabase.SessionsFor(admin).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET second_factor_setup_open = true WHERE id = @user", new { user }));
            await s.Connection.ExecuteAsync(s.Command("SELECT mcm.raise_alert('director', 'second_factor_reset', 'user', @user)", new { user }));
            await s.CommitAsync();
        }
        await using var host = HostFor(await SignInAsync(director));
        var review = await host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, false);
        Assert.AreEqual(1, review.Changes.Count(c => c.UserId == user && c.What == "Second step reset"));

    }

    [TestMethod]
    public async Task OnlyDirectorsSeeItAndExportingNeedsThePermission()
    {
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, true));
            Assert.IsInstanceOfType<Csla.Security.SecurityException>(ex.BusinessException);
        }
        var exporter = await TestData.CreateUserAsync("director", "export");
        await using (var host = HostFor(await SignInAsync(exporter)))
            Assert.IsGreaterThan(0, (await host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, true)).Users.Count);
        foreach (var role in new[] { "administrator", "case_worker", "reporter" })
        {
            var user = await TestData.CreateUserAsync(role);
            await using var host = HostFor(await SignInAsync(user));
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, false));
        }
    }

    [TestMethod]
    public async Task ADirectorSeesOnlyCaseNumbersTheyMaySee()
    {
        // TEAM-11: a Director who is a participant in a case doesn't see it unless assigned; the
        // review counts such assignments without naming the case.
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var hidden = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(hidden, worker);
        var person = await TestData.CreatePersonAsync("Sample", "Director" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @person WHERE id = @director", new { person, director }));
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@hidden, @person, 'reporting_party')
                """, new { hidden, person }));
            await s.CommitAsync();
        }
        await using var host = HostFor(await SignInAsync(director));
        var w = (await host.GetDataPortal<AccessReview>().PortalFetchAsync(Today.AddDays(-1), Today, false)).Users.Single(u => u.Id == worker);
        Assert.AreEqual("1 case you can't see", w.Cases);
    }

    private static async Task<string> NumberAsync(Guid caseId)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        return await conn.ExecuteScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId }) ?? "";
    }
}
