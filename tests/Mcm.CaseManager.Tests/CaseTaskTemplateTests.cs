using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Standard follow-up tasks from the Administrator's templates (CASE-10).</summary>
[TestClass]
public sealed class CaseTaskTemplateTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    /// <summary>A new template, as the Administrator adds it; its id and name (the host is gone afterwards).</summary>
    private static async Task<(Guid Id, string Name)> NewTemplateAsync(Guid admin, string taskEvent, int? dueDays, string priority)
    {
        await using var host = HostFor(await SignInAsync(admin));
        var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.CaseTaskTemplates);
        Assert.AreEqual("opened", item.TaskEvent);
        Assert.AreEqual("normal", item.TaskPriority);
        item.Name = Unique("Template ");
        item.Definition = "Synthetic instructions.";
        item.TaskEvent = taskEvent;
        item.DueDays = dueDays;
        item.TaskPriority = priority;
        item = await item.SaveAsync();
        return (item.Id, item.Name);
    }

    private static async Task RetireAsync(Guid admin, Guid id)
    {
        await using var host = HostFor(await SignInAsync(admin));
        var item = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.CaseTaskTemplates, id);
        item.Retired = true;
        item = await item.SaveAsync();
        Assert.IsTrue(item.Retired);
    }

    private sealed record TaskRow(string Title, string? Notes, Guid Owner, DateOnly? DueOn, string Priority);

    private static async Task<List<TaskRow>> TasksAsync(Guid caseId, Guid templateId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var rows = (await s.Connection.QueryAsync<(string, string?, Guid, DateTime?, string)>(s.Command("""
            SELECT title, notes, owner_user_id, due_on::timestamp, priority FROM mcm.task
             WHERE case_id = @caseId AND template_id = @templateId
            """, new { caseId, templateId })))
            .Select(r => new TaskRow(r.Item1, r.Item2, r.Item3, r.Item4 is { } d ? DateOnly.FromDateTime(d) : null, r.Item5))
            .ToList();
        await s.CommitAsync();
        return rows;
    }

    private static async Task<(DateOnly Opened, DateOnly Today)> DatesAsync(Guid caseId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var row = await s.Connection.QuerySingleAsync<(DateTime, DateTime)>(s.Command("""
            SELECT (opened_at AT TIME ZONE 'America/Chicago')::date::timestamp,
                   (now() AT TIME ZONE 'America/Chicago')::date::timestamp
              FROM mcm.case_file WHERE id = @caseId
            """, new { caseId }));
        await s.CommitAsync();
        return (DateOnly.FromDateTime(row.Item1), DateOnly.FromDateTime(row.Item2));
    }

    private static async Task SetOpenedAsync(Guid caseId, int daysAgo)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_file SET opened_at = now() - make_interval(days => @daysAgo) WHERE id = @caseId", new { caseId, daysAgo }));
        await s.CommitAsync();
    }

    private static async Task SetApprovalAsync(bool on)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.setting SET value = @value WHERE name = 'closure_needs_approval'", new { value = on ? "true" : "false" }));
        await s.CommitAsync();
    }

    [TestMethod]
    public async Task OnlyTheAdministratorMaintainsTemplatesAndTheirTimingIsChecked()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.CaseTaskTemplates));

        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.CaseTaskTemplates);
            item.Name = Unique("Template ");
            item.DueDays = 366;
            Assert.IsFalse(item.IsSavable, "Due within a year.");
            item.DueDays = -1;
            Assert.IsFalse(item.IsSavable);
            item.DueDays = 0;
            item.TaskEvent = "not-an-event";
            item.TaskPriority = "urgent";
            item = await item.SaveAsync();
            var saved = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.CaseTaskTemplates, item.Id);
            Assert.AreEqual("opened", saved.TaskEvent, "An unknown choice falls back to the default.");
            Assert.AreEqual("normal", saved.TaskPriority);
            Assert.AreEqual(0, saved.DueDays);
            saved.Retired = true;
            saved = await saved.SaveAsync();
            Assert.IsTrue(saved.Retired);

            var list = await host.GetDataPortal<LookupAdminList>().PortalFetchAsync(LookupLists.CaseTaskTemplates);
            Assert.AreEqual("When a case opens, due the same day", list.Single(x => x.Id == item.Id).TaskWhen);
            Assert.AreEqual("When a case opens, due in 2 days, high priority", list.Single(x => x.Name == "48-hour check-in").TaskWhen);
        }
    }

    [TestMethod]
    public async Task TheFirstCaseWorkerGetsTheOpeningTasksOnce()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var first = await TestData.CreateUserAsync("case_worker");
        var second = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var template = await NewTemplateAsync(admin, "opened", 3, "high");
        var retired = await NewTemplateAsync(admin, "opened", 1, "normal");
        var closing = await NewTemplateAsync(admin, "closed", null, "low");
        await RetireAsync(admin, retired.Id);
        try
        {
            var caseId = await TestData.CreateCaseAsync();
            await SetOpenedAsync(caseId, 1);
            await using var host = HostFor(await SignInAsync(director));
            var assign = host.GetDataPortal<AssignCaseWorkerCommand>();

            await assign.PortalExecuteAsync(caseId, reader, CaseAccess.Read, false);
            Assert.IsEmpty(await TasksAsync(caseId, template.Id), "A read-only assignment isn't the case worker.");

            await assign.PortalExecuteAsync(caseId, first, CaseAccess.Edit, false);
            var task = (await TasksAsync(caseId, template.Id)).Single();
            var (opened, _) = await DatesAsync(caseId);
            Assert.AreEqual(template.Name, task.Title);
            Assert.AreEqual("Synthetic instructions.", task.Notes);
            Assert.AreEqual(first, task.Owner, "The lead contact gets it.");
            Assert.AreEqual(opened.AddDays(3), task.DueOn, "Due counting from the day the case opened.");
            Assert.AreEqual("high", task.Priority);
            Assert.IsEmpty(await TasksAsync(caseId, retired.Id), "A retired template makes nothing.");
            Assert.IsEmpty(await TasksAsync(caseId, closing.Id), "Closing tasks wait for the case to close.");

            // A later lead, or the case's second case worker, gets no second set.
            await assign.PortalExecuteAsync(caseId, second, CaseAccess.Edit, true);
            Assert.HasCount(1, await TasksAsync(caseId, template.Id));
        }
        finally
        {
            await RetireAsync(admin, template.Id);
            await RetireAsync(admin, closing.Id);
        }
    }

    [TestMethod]
    public async Task GivingAReadOnlyCaseWorkerEditAccessFirstAlsoMakesTheOpeningTasks()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var dated = await NewTemplateAsync(admin, "opened", 2, "normal");
        var undated = await NewTemplateAsync(admin, "opened", null, "normal");
        try
        {
            var caseId = await TestData.CreateCaseAsync();
            await SetOpenedAsync(caseId, 30);
            await using var host = HostFor(await SignInAsync(director));
            var assignmentId = (await host.GetDataPortal<AssignCaseWorkerCommand>()
                .PortalExecuteAsync(caseId, worker, CaseAccess.Read, false)).AssignmentId;
            Assert.IsEmpty(await TasksAsync(caseId, dated.Id));

            await host.GetDataPortal<SetAssignmentAccessCommand>().PortalExecuteAsync(caseId, assignmentId, CaseAccess.Edit);
            var (_, today) = await DatesAsync(caseId);
            var task = (await TasksAsync(caseId, dated.Id)).Single();
            Assert.AreEqual(worker, task.Owner);
            Assert.AreEqual(today, task.DueOn, "Never due before the day it is made.");
            Assert.IsNull((await TasksAsync(caseId, undated.Id)).Single().DueOn, "No due date stays none.");
        }
        finally
        {
            await RetireAsync(admin, dated.Id);
            await RetireAsync(admin, undated.Id);
        }
    }

    [TestMethod]
    public async Task ClosingAndReopeningMakeTheirTasksForTheLead()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var lead = await TestData.CreateUserAsync("case_worker");
        var closing = await NewTemplateAsync(admin, "closed", 7, "low");
        var reopening = await NewTemplateAsync(admin, "reopened", 0, "high");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await SetApprovalAsync(false);
        try
        {
            await using var host = HostFor(await SignInAsync(lead));
            var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
            close.Reason = "Located safe.";
            close = await close.SaveAsync();
            Assert.IsTrue(close.Closed);
            var (_, today) = await DatesAsync(caseId);
            var closed = (await TasksAsync(caseId, closing.Id)).Single();
            Assert.AreEqual(lead, closed.Owner);
            Assert.AreEqual(today.AddDays(7), closed.DueOn);
            Assert.AreEqual("low", closed.Priority);
            Assert.IsEmpty(await TasksAsync(caseId, reopening.Id));

            await host.GetDataPortal<ReopenCaseCommand>().PortalExecuteAsync(caseId, "New sighting reported.");
            var reopened = (await TasksAsync(caseId, reopening.Id)).Single();
            Assert.AreEqual(lead, reopened.Owner);
            Assert.AreEqual(today, reopened.DueOn);
            Assert.HasCount(1, await TasksAsync(caseId, closing.Id));
        }
        finally
        {
            await SetApprovalAsync(true);
            await RetireAsync(admin, closing.Id);
            await RetireAsync(admin, reopening.Id);
        }
    }
}
