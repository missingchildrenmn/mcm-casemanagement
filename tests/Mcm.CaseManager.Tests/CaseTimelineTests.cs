using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The case timeline (CASE-9).</summary>
[TestClass]
public sealed class CaseTimelineTests
{
    [TestMethod]
    public async Task TheTimelineListsWhatHappenedInDateOrderAndIsLogged()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);

        Guid typeId;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            typeId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "SELECT id FROM mcm.publicity_type WHERE name = 'Shared public information'", null));
            await s.CommitAsync();
        }

        await using var host = HostFor(await SignInAsync(editor));
        var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
        task.Title = "Synthetic timeline task";
        task = await task.SaveAsync();
        task.Complete("Done for the test");
        task = await task.SaveAsync();
        var dropped = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
        dropped.Title = "Synthetic dropped task";
        dropped = await dropped.SaveAsync();
        dropped.Cancel("Not needed");
        dropped = await dropped.SaveAsync();

        var p =await host.GetDataPortal<PublicityEdit>().PortalCreateAsync(caseId);
        p.TypeId = typeId.ToString();
        p.StartedOn = new DateTime(2026, 3, 5);
        p.Source = "https://news.example.org/synthetic-story";
        p = await p.SaveAsync();

        var timeline = await host.GetDataPortal<CaseTimeline>().PortalFetchAsync(caseId);
        var entries = timeline.Entries.ToList();
        // The publicity date (typed in, earlier than today) sorts before the case was entered.
        Assert.AreEqual(CaseTimelineKinds.Publicity, entries[0].Kind);
        Assert.AreEqual(CaseTimelineKinds.Case, entries[1].Kind);
        Assert.IsTrue(entries.Any(e => e.Kind == CaseTimelineKinds.Task && e.Title == "Task added: Synthetic timeline task" && e.LinkId == task.Id));
        Assert.IsTrue(entries.Any(e => e.Kind == CaseTimelineKinds.Task && e.Title.StartsWith("Task done", StringComparison.Ordinal)
            && e.Detail == "Done for the test"));
        Assert.IsTrue(entries.Any(e => e.Title == "Task cancelled: Synthetic dropped task"));
        Assert.IsFalse(entries.Any(e => e.Title == "Task done: Synthetic dropped task"));
        var publicity = entries.Single(e => e.Kind == CaseTimelineKinds.Publicity);
        Assert.IsTrue(publicity.DateOnly);
        Assert.AreEqual(new DateOnly(2026, 3, 5), McmTime.LocalDate(publicity.At));
        Assert.AreEqual(p.Id, publicity.LinkId);
        var days = entries.Select(e => McmTime.LocalDate(e.At)).ToList();
        CollectionAssert.AreEqual(days, days.Order().ToList());

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @editor AND detail = 'timeline' AND @caseId = ANY(record_ids)",
            new { editor, caseId }));
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @editor AND detail = 'case timeline' AND record_type = 'task' AND @id = ANY(record_ids)",
            new { editor, id = task.Id }));

        // Someone not on the case gets nothing, and the attempt is logged.
        await using var outsiderHost = HostFor(await SignInAsync(outsider));
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await outsiderHost.GetDataPortal<CaseTimeline>().PortalFetchAsync(caseId));
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @outsider AND action = 'access-denied' AND @caseId = ANY(record_ids)",
            new { outsider, caseId }));
    }
}
