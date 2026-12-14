using Csla;
using Dapper;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Tasks (TASK-1, TASK-2) through the business layer and the real database.</summary>
[TestClass]
public sealed class TaskTests
{
    private static DateTime Today => McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);

    [TestMethod]
    public async Task ATaskIsCreatedForItsCreatorAndCompleted()
    {
        var intake = await TestData.CreateUserAsync("intake");
        Guid id;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            Assert.AreEqual(intake, task.OwnerUserId);
            Assert.IsFalse(task.IsValid, "a title is required");
            task.Title = "Call the school back";
            task.DueOn = Today.AddDays(2);
            task = await task.SaveAsync();
            id = task.Id;

            task.Complete("Left a message");
            task = await task.SaveAsync();
            Assert.AreEqual(TaskValues.StatusDone, task.Status);

            var fetched = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(id);
            Assert.IsNotNull(fetched.CompletedAt);
            Assert.AreEqual("Left a message", fetched.CompletionNote);
            Assert.IsNotNull(fetched.CompletedByName);

            fetched.Reopen();
            fetched = await fetched.SaveAsync();
            var reopened = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(id);
            Assert.IsTrue(reopened.IsOpen);
            Assert.IsNull(reopened.CompletedAt);
            Assert.IsNull(reopened.CompletionNote);
        }
    }

    /// <summary>TASK-2: the user's open tasks come overdue first, then by due date; done ones are left out.</summary>
    [TestMethod]
    public async Task MyOpenTasksAreOverdueFirst()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        async Task<Guid> AddAsync(string title, int? dueInDays, bool done = false)
        {
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            task.Title = title;
            task.DueOn = dueInDays is { } d ? Today.AddDays(d) : null;
            if (done)
                task.Complete(null);
            return (await task.SaveAsync()).Id;
        }
        var none = await AddAsync("No date", null);
        var later = await AddAsync("Later", 10);
        var overdue = await AddAsync("Overdue", -3);
        var soon = await AddAsync("Soon", 1);
        var finished = await AddAsync("Finished", -1, done: true);

        var list = await host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.MyOpen, string.Empty, Guid.Empty);
        var ids = list.Select(t => t.Id).ToList();
        CollectionAssert.AreEqual(new[] { overdue, soon, later, none }, ids);
        CollectionAssert.DoesNotContain(ids, finished);
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        Assert.IsTrue(list[0].IsOverdue(today));
        Assert.IsTrue(list[1].IsDueSoon(today));
    }

    /// <summary>A task on a record is visible to whoever may see the record; an unlinked one only to its people and Directors.</summary>
    [TestMethod]
    public async Task VisibilityFollowsTheRecord()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var other = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        Guid onInquiry, unlinked, inquiryId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            inquiryId = (await (await host.GetDataPortal<InquiryEdit>().PortalCreateAsync()).SaveAsync()).Id;
            var linked = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Inquiry, inquiryId);
            Assert.AreEqual(RecordRef.Inquiry, linked.RecordKind);
            linked.Title = "Ask for the police report number";
            onInquiry = (await linked.SaveAsync()).Id;
            var mine = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            mine.Title = "Private reminder";
            unlinked = (await mine.SaveAsync()).Id;
        }

        await using (var host = HostFor(await SignInAsync(other)))
        {
            Assert.AreEqual(onInquiry, (await host.GetDataPortal<TaskEdit>().PortalFetchAsync(onInquiry)).Id);
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<TaskEdit>().PortalFetchAsync(unlinked));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
            var list = await host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.ForRecord, RecordRef.Inquiry, inquiryId);
            Assert.AreEqual(onInquiry, list.Single().Id);
        }
        await using (var host = HostFor(await SignInAsync(director)))
            Assert.AreEqual(unlinked, (await host.GetDataPortal<TaskEdit>().PortalFetchAsync(unlinked)).Id);
    }

    /// <summary>TASK-4: Directors see everyone's open tasks and give someone's to someone else.</summary>
    [TestMethod]
    public async Task DirectorsSeeAndReassignEveryonesTasks()
    {
        var director = await TestData.CreateUserAsync("director");
        var leaving = await TestData.CreateUserAsync("case_worker");
        var staying = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, leaving);
        await TestData.AssignAsync(caseId, staying);

        Guid onCase, unlinked;
        await using (var host = HostFor(await SignInAsync(leaving)))
        {
            var t = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
            t.Title = "Synthetic: call the family back";
            t.DueOn = Today.AddDays(-1);
            onCase = (await t.SaveAsync()).Id;
            var u = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            u.Title = "Synthetic: return the binder";
            unlinked = (await u.SaveAsync()).Id;
        }

        await using (var host = HostFor(await SignInAsync(director)))
        {
            var owners = await host.GetDataPortal<TaskOwnerList>().PortalFetchAsync();
            var row = owners.Single(o => o.UserId == leaving);
            Assert.AreEqual(2, row.Open);
            Assert.AreEqual(1, row.Overdue);
            var theirs = await host.GetDataPortal<TaskList>().PortalFetchAsync(leaving);
            CollectionAssert.AreEquivalent(new[] { onCase, unlinked }, theirs.Select(t => t.Id).ToArray());
            Assert.IsTrue((await host.GetDataPortal<TaskList>().PortalFetchAsync(Guid.Empty)).Any(t => t.Id == onCase));

            // To someone who can't see the case: only the unlinked task moves.
            // The list changed since the Director looked: refused.
            var stale = await Assert.ThrowsAsync<DataPortalException>(async () =>
                await host.GetDataPortal<ReassignTasksCommand>().PortalExecuteAsync(leaving, outsider, "an older list"));
            Assert.IsInstanceOfType<ConcurrencyException>(stale.BusinessException);
            var first = await host.GetDataPortal<ReassignTasksCommand>().PortalExecuteAsync(leaving, outsider, row.Fingerprint);
            Assert.AreEqual(1, first.Moved);
            Assert.AreEqual(1, first.Kept);
            var now = (await host.GetDataPortal<TaskOwnerList>().PortalFetchAsync()).Single(o => o.UserId == leaving);
            Assert.AreNotEqual(row.Fingerprint, now.Fingerprint);
            var second = await host.GetDataPortal<ReassignTasksCommand>().PortalExecuteAsync(leaving, staying, now.Fingerprint);
            Assert.AreEqual(1, second.Moved);
            Assert.AreEqual(0, second.Kept);
            Assert.AreEqual(0, (await host.GetDataPortal<TaskList>().PortalFetchAsync(leaving)).Count);
        }
        await using (var host = HostFor(await SignInAsync(staying)))
            Assert.IsTrue((await host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.MyOpen, string.Empty, Guid.Empty)).Any(t => t.Id == onCase));

        // Not for anyone else.
        await using (var host = HostFor(await SignInAsync(staying)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(async () => await host.GetDataPortal<TaskList>().PortalFetchAsync(Guid.Empty));
            Assert.IsInstanceOfType<Csla.Security.SecurityException>(ex.BusinessException);
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () => await host.GetDataPortal<TaskOwnerList>().PortalFetchAsync());
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<ReassignTasksCommand>().PortalExecuteAsync(outsider, staying, string.Empty));
        }
    }

    [TestMethod]
    public async Task ATaskCanOnlyGoToSomeoneWhoWorksWithRecords()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(intake));
        var task = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
        task.Title = "Something";
        task.OwnerUserId = admin;
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => task.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task ATaskOnACaseGoesOnlyToSomeoneWhoCanSeeTheCase()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var unassigned = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        await using var host = HostFor(await SignInAsync(worker));
        var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
        task.Title = "Synthetic case follow-up";
        task.OwnerUserId = unassigned;
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => task.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        task.OwnerUserId = worker;
        var saved = await task.SaveAsync();
        saved.OwnerUserId = unassigned;
        ex = await Assert.ThrowsAsync<DataPortalException>(() => saved.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task ATaskOnARecordYouCantSeeIsRefused()    {
        var intake = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        await using var host = HostFor(await SignInAsync(intake));
        var ex = await Assert.ThrowsAsync<DataPortalException>(
            () => host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
    }

    [TestMethod]
    [DataRow("administrator")]
    [DataRow("reporter")]
    public async Task RolesWithoutRecordAccessCantUseTasks(string role)
    {
        var user = await TestData.CreateUserAsync(role);
        await using var host = HostFor(await SignInAsync(user));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => host.GetDataPortal<TaskEdit>().PortalCreateAsync());
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.MyOpen, string.Empty, Guid.Empty));
    }

    [TestMethod]
    public async Task AStaleTaskIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var task = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
        task.Title = "One";
        var id = (await task.SaveAsync()).Id;
        var a = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(id);
        var b = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(id);
        a.Title = "Two";
        a = await a.SaveAsync();
        Assert.AreEqual("Two", a.Title);
        b.Priority = "high";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => b.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsGreaterThan(0L, await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM audit.access_log WHERE record_type = 'task' AND @id = ANY(record_ids) AND action = 'view'", new { id }));
    }

    /// <summary>A task of someone who is no longer active can still be finished without reassigning it.</summary>
    [TestMethod]
    public async Task ATaskOfSomeoneWhoLeftCanStillBeFinished()
    {
        var leaver = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        Guid id;
        await using (var host = HostFor(await SignInAsync(leaver)))
        {
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            task.Title = "Unfinished";
            id = (await task.SaveAsync()).Id;
        }
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
            await owner.ExecuteAsync("UPDATE mcm.app_user SET status = 'disabled' WHERE id = @leaver", new { leaver });

        await using var directorHost = HostFor(await SignInAsync(director));
        var stored = await directorHost.GetDataPortal<TaskEdit>().PortalFetchAsync(id);
        stored.Complete("Closed after they left");
        stored = await stored.SaveAsync();
        Assert.AreEqual(TaskValues.StatusDone, stored.Status);
    }
}