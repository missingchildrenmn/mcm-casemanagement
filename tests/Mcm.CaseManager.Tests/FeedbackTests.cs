using Csla;
using Dapper;
using Mcm.CaseManager.Business.Feedback;
using Mcm.CaseManager.Components;
using Npgsql;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Feedback from testing, and the triage agent's login (deploy/runbooks/feedback-triage.md).</summary>
[TestClass]
public sealed class FeedbackTests
{
    private const string TriagePassword = "triage-test-password";

    private static async Task<Guid> SendAsync(Guid user, string body, string route = "/cases/{CaseId:guid}/timeline", string component = "CaseTimelinePage")
    {
        await using var host = HostFor(await SignInAsync(user));
        var f = await host.GetDataPortal<FeedbackEdit>().PortalCreateAsync(route, component);
        Assert.IsTrue(f.IsOpen, "The test database takes feedback.");
        f.Body = body;
        Assert.IsTrue(f.IsValid, string.Join("; ", f.BrokenRulesCollection.Select(r => r.Description)));
        return (await f.SaveAsync()).Id;
    }

    private sealed record Item(Guid Id, string Body, string? PageRoute, string Status, string StatusText, string? IssueUrl, string? Reply, DateTime? RepliedAt);

    /// <summary>Copied out while the host is alive: objects from a disposed host can't be read.</summary>
    private static async Task<List<Item>> ListAsync(Guid user, bool everyone)
    {
        await using var host = HostFor(await SignInAsync(user));
        var list = await host.GetDataPortal<FeedbackList>().PortalFetchAsync(everyone);
        return [.. list.Select(f => new Item(f.Id, f.Body, f.PageRoute, f.Status, f.StatusText, f.IssueUrl, f.Reply, f.RepliedAt))];
    }

    [TestMethod]
    public async Task EveryoneCanSendFeedbackAndSeesOnlyTheirOwn()
    {
        var reporter = await TestData.CreateUserAsync("reporter");
        var worker = await TestData.CreateUserAsync("case_worker");

        var mine = await SendAsync(reporter, "The Print button did nothing.");
        var theirs = await SendAsync(worker, "Saving took a long time.", "/hours", "HoursPage");

        var own = await ListAsync(reporter, everyone: false);
        Assert.AreEqual(1, own.Count);
        var item = own.Single();
        Assert.AreEqual(mine, item.Id);
        Assert.AreEqual("The Print button did nothing.", item.Body);
        Assert.AreEqual("/cases/{CaseId:guid}/timeline", item.PageRoute);
        Assert.AreEqual("new", item.Status);
        Assert.IsFalse((await ListAsync(worker, everyone: false)).Any(f => f.Id == mine));
        Assert.IsTrue(await AccessLoggedAsync(reporter, mine), "Reading your own feedback is logged too.");

        // Who and where are recorded by the server, never from the form.
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var row = await s.Connection.QuerySingleAsync<(Guid UserId, string UserName, string PageComponent)>(s.Command(
            "SELECT f.user_id, f.user_name, f.page_component FROM mcm.feedback f WHERE f.id = @theirs", new { theirs }));
        Assert.AreEqual(worker, row.UserId);
        Assert.AreEqual("HoursPage", row.PageComponent);
        Assert.IsFalse(string.IsNullOrWhiteSpace(row.UserName));
    }

    private static async Task<bool> AccessLoggedAsync(Guid user, Guid feedback)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        return await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @user AND record_type = 'feedback' AND @feedback = ANY(record_ids))",
            new { user, feedback }));
    }

    [TestMethod]
    public async Task OnlyAdministratorsSeeEveryonesFeedbackAndItIsAccessLogged()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var sent = await SendAsync(worker, "The menu is too long.");

        var all = await ListAsync(admin, everyone: true);
        Assert.IsTrue(all.Any(f => f.Id == sent));

        await Assert.ThrowsAsync<DataPortalException>(() => ListAsync(director, everyone: true));

        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @admin AND record_type = 'feedback' AND @sent = ANY(record_ids))",
            new { admin, sent })));
    }

    [TestMethod]
    public async Task EmptyFeedbackIsInvalid()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var f = await host.GetDataPortal<FeedbackEdit>().PortalCreateAsync(string.Empty, string.Empty);
        Assert.IsEmpty(f.BrokenRulesCollection, "A fresh form opens without an error.");
        f.Body = "   ";
        Assert.IsFalse(f.IsSavable);
        Assert.IsNull(f.PageRoute);
    }

    [TestMethod]
    public void OnlyTheAppsOwnPagePatternsAreKept()
    {
        Assert.AreEqual(("/cases/{CaseId:guid}/timeline", "CaseTimelinePage"),
            FeedbackPages.Validate("/cases/{CaseId:guid}/timeline", "CaseTimelinePage"));
        // A real address (with an id) or a made-up page is never stored.
        Assert.AreEqual((string.Empty, "CaseTimelinePage"),
            FeedbackPages.Validate("/cases/0193b0a4-1111-7000-8000-000000000001/timeline", "CaseTimelinePage"));
        Assert.AreEqual((string.Empty, string.Empty), FeedbackPages.Validate("/hours", "NotAPage"));

        var link = FeedbackPages.LinkFor(typeof(Mcm.CaseManager.Components.Pages.Cases.CaseTimelinePage),
            "cases/0193b0a4-1111-7000-8000-000000000001/timeline?tab=all");
        Assert.AreEqual("feedback?page=%2Fcases%2F%7BCaseId%3Aguid%7D%2Ftimeline&component=CaseTimelinePage", link);
        Assert.AreEqual("feedback", FeedbackPages.LinkFor(null, "anything"));
        Assert.AreEqual("feedback?page=%2Fhours&component=HoursPage", FeedbackPages.LinkFor(typeof(Mcm.CaseManager.Components.Pages.Team.HoursPage), "hours"));
    }

    [TestMethod]
    public async Task WhatWasSentCantBeChanged()
    {
        var user = await TestData.CreateUserAsync("intake");
        var id = await SendAsync(user, "Original words.");
        // The app login only stores and reads feedback.
        await using (var s = await TestDatabase.SessionsFor(user).BeginAsync())
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.feedback SET reply = 'Fake answer' WHERE id = @id", new { id })));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState, denied.MessageText);
        }
        await using (var s = await TestDatabase.SessionsFor(user).BeginAsync())
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.feedback WHERE id = @id", new { id })));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState, denied.MessageText);
        }
        // Not even the owner can change what was sent.
        await using var owner = new NpgsqlConnection(TestDatabase.OwnerConnectionString);
        await owner.OpenAsync();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => owner.ExecuteAsync(
            "UPDATE mcm.feedback SET body = 'Changed' WHERE id = @id", new { id }));
        Assert.AreEqual(PostgresErrorCodes.CheckViolation, ex.SqlState, ex.MessageText);
    }

    /// <summary>
    /// The grants in deploy/db/feedback-triage.sql: the triage login reads feedback and sets the
    /// status, issue link and reply, and nothing else.
    /// </summary>
    [TestMethod]
    public async Task TheTriageLoginAnswersFeedbackAndSeesNothingElse()
    {
        await CreateTriageLoginAsync();
        var user = await TestData.CreateUserAsync("case_worker");
        var id = await SendAsync(user, "Where is the export?");

        await using (var triage = new NpgsqlConnection(TestDatabase.ConnectionStringFor("mcm", "mcm_triage", TriagePassword)))
        {
            await triage.OpenAsync();
            Assert.AreEqual("Where is the export?", await triage.ExecuteScalarAsync<string>(
                "SELECT body FROM mcm.feedback WHERE id = @id", new { id }));
            // Setting an app user id doesn't make the answer look like that user's.
            await triage.ExecuteAsync($"SET app.user_id = '{user}'");
            await triage.ExecuteAsync("""
                UPDATE mcm.feedback
                   SET status = 'issue_opened', issue_url = 'https://github.com/missingchildrenmn/mcm-casemanagement/issues/1',
                       reply = 'Tracked in the linked issue.'
                 WHERE id = @id
                """, new { id });

            var denied = await Assert.ThrowsAsync<PostgresException>(() => triage.ExecuteAsync(
                "UPDATE mcm.feedback SET body = 'x' WHERE id = @id", new { id }));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            denied = await Assert.ThrowsAsync<PostgresException>(() => triage.ExecuteScalarAsync<long>("SELECT count(*) FROM mcm.person"));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            denied = await Assert.ThrowsAsync<PostgresException>(() => triage.ExecuteScalarAsync<long>("SELECT count(*) FROM mcm.app_user"));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        var item = (await ListAsync(user, everyone: false)).Single(f => f.Id == id);
        Assert.AreEqual("Issue opened", item.StatusText);
        Assert.AreEqual("Tracked in the linked issue.", item.Reply);
        Assert.IsNotNull(item.RepliedAt);
        Assert.AreEqual("https://github.com/missingchildrenmn/mcm-casemanagement/issues/1", item.IssueUrl);

        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.feedback' AND record_id = @id AND db_login = 'mcm_triage' AND user_id IS NULL)",
            new { id })));
        // The free text is never copied into the change log.
        Assert.IsFalse(await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.feedback' AND record_id = @id AND new_values::text LIKE '%Where is the export%')",
            new { id })));
    }

    /// <summary>Runs the script's statements that don't need psql (role, connect, grants).</summary>
    private static async Task CreateTriageLoginAsync()
    {
        var script = await File.ReadAllLinesAsync(Path.Combine(RepositoryRoot(), "deploy", "db", "feedback-triage.sql"));
        var grants = script.Where(l => l.StartsWith("GRANT ", StringComparison.Ordinal) || l.StartsWith("SET ROLE", StringComparison.Ordinal) || l.StartsWith("RESET ROLE", StringComparison.Ordinal))
            .Select(l => l.Replace(":\"db\"", "mcm", StringComparison.Ordinal))
            .ToList();
        Assert.IsTrue(grants.Count >= 4, "The script's grants were found.");
        await using var admin = new NpgsqlConnection(TestDatabase.SuperuserConnectionString);
        await admin.OpenAsync();
        if (!await admin.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'mcm_triage')"))
            await admin.ExecuteAsync($"CREATE ROLE mcm_triage LOGIN PASSWORD '{TriagePassword}'");
        foreach (var statement in grants)
            await admin.ExecuteAsync(statement);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mcm.CaseManager.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("The repository root wasn't found.");
    }
}
