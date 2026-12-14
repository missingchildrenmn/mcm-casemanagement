using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Category changes (CASE-14), tags with history (CASE-15, CASE-16), closure requests, approval
/// and reopening (CASE-7, CASE-13, CASE-23).
/// </summary>
[TestClass]
public sealed class CaseStatusTests
{
    private static async Task<List<Guid>> CategoriesAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var ids = (await s.Connection.QueryAsync<Guid>(s.Command(
            "SELECT id FROM mcm.case_category WHERE NOT retired ORDER BY sort_order, name", null))).ToList();
        await s.CommitAsync();
        return ids;
    }

    private static async Task<Guid> NewTagAsync(Guid? parent = null, bool retired = false)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "INSERT INTO mcm.tag (parent_id, name, retired) VALUES (@parent, @name, @retired) RETURNING id",
            new { parent, name = "Test tag " + Guid.NewGuid().ToString("N")[..8], retired }));
        await s.CommitAsync();
        return id;
    }

    private static async Task SetApprovalAsync(bool on)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.setting SET value = @value WHERE name = 'closure_needs_approval'", new { value = on ? "true" : "false" }));
        await s.CommitAsync();
    }

    [TestMethod]
    public async Task TheCurrentCategoryChangesWithAReasonWhileOpen()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        var categories = await CategoriesAsync();

        await using (var host = HostFor(await SignInAsync(reader)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<ChangeCategoryCommand>().PortalExecuteAsync(caseId, categories[1], "Read-only can't."));

        await using var editorHost = HostFor(await SignInAsync(editor));
        var c = await editorHost.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        var to = categories.First(x => x != c.CurrentCategoryId);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await editorHost.GetDataPortal<ChangeCategoryCommand>().PortalExecuteAsync(caseId, to, "  "));
        await editorHost.GetDataPortal<ChangeCategoryCommand>().PortalExecuteAsync(caseId, to, "New information from the family.");
        c = await editorHost.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual(to, c.CurrentCategoryId);
        Assert.AreNotEqual(c.OpeningCategory, c.CurrentCategory);
        var change = c.CategoryChanges.Single();
        Assert.AreEqual("New information from the family.", change.Reason);
        Assert.AreEqual(c.CurrentCategory, change.ToCategory);
    }

    [TestMethod]
    public async Task TagsAreAddedAndRemovedAndTheHistoryKeepsThem()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var parent = await NewTagAsync();
        var child = await NewTagAsync(parent);
        var retired = await NewTagAsync(retired: true);
        await using var host = HostFor(await SignInAsync(editor));
        var add = host.GetDataPortal<AddCaseTagCommand>();
        var remove = host.GetDataPortal<RemoveCaseTagCommand>();

        await add.PortalExecuteAsync(caseId, child);
        await add.PortalExecuteAsync(caseId, parent); // more than one from the same branch (CASE-15)
        await add.PortalExecuteAsync(caseId, child);  // already there: no second row
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await add.PortalExecuteAsync(caseId, retired));
        await remove.PortalExecuteAsync(caseId, child);
        await add.PortalExecuteAsync(caseId, child);

        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        CollectionAssert.AreEquivalent(new[] { parent, child }, c.Tags.Current.Select(t => t.TagId).ToArray());
        Assert.HasCount(3, c.Tags, "The removed row stays in the history (CASE-16).");
        Assert.IsNotNull(c.Tags.Single(t => !t.IsCurrent).RemovedBy);
    }

    [TestMethod]
    public async Task ACaseWorkerAsksToCloseAndADirectorDecides()
    {
        await SetApprovalAsync(true);
        var director = await TestData.CreateUserAsync("director");
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var keep = await NewTagAsync();
        var drop = await NewTagAsync();
        var categories = await CategoriesAsync();

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            await host.GetDataPortal<AddCaseTagCommand>().PortalExecuteAsync(caseId, keep);
            await host.GetDataPortal<AddCaseTagCommand>().PortalExecuteAsync(caseId, drop);

            var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
            Assert.IsFalse(close.ClosesNow);
            Assert.HasCount(2, close.Tags);
            Assert.IsFalse(close.IsSavable, "Needs a reason.");
            close.Reason = "Located safe.";
            close.ClosingCategoryId = categories[^1];
            close.SetKeep(drop, false);
            close = await close.SaveAsync();
            Assert.IsFalse(close.Closed);

            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsTrue(c.IsOpen);
            Assert.IsNotNull(c.ClosureRequests.Pending);
            Assert.HasCount(2, c.Tags.Current, "Unticked tags are removed only when the case closes (CASE-23).");
            // One waiting request at a time; a case worker can't decide it.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId));
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<DecideClosureCommand>().PortalExecuteAsync(caseId, c.ClosureRequests.Pending!.Id, true, ""));
        }

        await using (var host = HostFor(await SignInAsync(director)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsTrue(c.CanDecideClosure);
            var pending = c.ClosureRequests.Pending!.Id;
            await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            {
                Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM mcm.alert WHERE user_id = @director AND kind = 'closure_request' AND record_id = @caseId",
                    new { director, caseId }));
            }
            // Declining needs a note.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<DecideClosureCommand>().PortalExecuteAsync(caseId, pending, false, ""));
            await host.GetDataPortal<DecideClosureCommand>().PortalExecuteAsync(caseId, pending, false, "Wait for the police report.");
            c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsNull(c.ClosureRequests.Pending);
            Assert.IsTrue(c.IsOpen);
            Assert.HasCount(2, c.Tags.Current, "A declined request leaves the tags as they were.");
        }

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
            close.Reason = "Located safe; report received.";
            close.SetKeep(drop, false);
            close = await close.SaveAsync();
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            await host.GetDataPortal<DecideClosureCommand>().PortalExecuteAsync(caseId, c.ClosureRequests.Pending!.Id, true, "");
            c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsFalse(c.IsOpen);
            Assert.AreEqual(c.CurrentCategory, c.ClosingCategory, "The closing category defaulted to the current one (CASE-14).");
            Assert.AreEqual("Located safe; report received.", c.ClosureReason);
            Assert.AreEqual("closed", c.StatusHistory[^1].ToStatus);
            Assert.AreEqual(keep, c.Tags.Current.Single().TagId, "The unticked tag went when the case closed (CASE-23).");
            // The tags reviewed at closure stay as they are (CASE-23).
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<AddCaseTagCommand>().PortalExecuteAsync(caseId, drop));
            // Every Director's alert about the request is done with once it is decided.
            await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            {
                Assert.AreEqual(0, await connection.ExecuteScalarAsync<int>(
                    "SELECT count(*) FROM mcm.alert WHERE kind = 'closure_request' AND record_id = @caseId AND read_at IS NULL", new { caseId }));
            }
            // Closed: the category no longer changes.
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<ChangeCategoryCommand>().PortalExecuteAsync(caseId, categories[0] == c.CurrentCategoryId ? categories[1] : categories[0], "x"));
        }
    }

    [TestMethod]
    public async Task WithoutApprovalACaseWorkerClosesAndAnEditorReopens()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        // A request made while approval was on doesn't block closing once it is off.
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var request = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
            request.Reason = "Asked while approval was on.";
            request = await request.SaveAsync();
            Assert.IsFalse(request.Closed);
        }
        await SetApprovalAsync(false);
        try
        {
            await using (var host = HostFor(await SignInAsync(editor)))
            {
                var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
                Assert.IsTrue(close.ClosesNow);
                close.Reason = "Located safe.";
                close = await close.SaveAsync();
                Assert.IsTrue(close.Closed);
            }
            await using (var host = HostFor(await SignInAsync(reader)))
            {
                var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
                Assert.IsFalse(c.CanReopen, "Read-only access doesn't reopen.");
                await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                    await host.GetDataPortal<ReopenCaseCommand>().PortalExecuteAsync(caseId, "New sighting."));
            }
            await using (var host = HostFor(await SignInAsync(editor)))
            {
                await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                    await host.GetDataPortal<ReopenCaseCommand>().PortalExecuteAsync(caseId, " "));
                await host.GetDataPortal<ReopenCaseCommand>().PortalExecuteAsync(caseId, "New sighting reported.");
                var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
                Assert.IsTrue(c.IsOpen);
                Assert.IsNull(c.ClosingCategory);
                Assert.AreEqual(ClosureDecisions.Declined, c.ClosureRequests.Single(r => r.Reason == "Asked while approval was on.").Decision);
                Assert.AreEqual("New sighting reported.", c.StatusHistory[^1].Reason);
            }
        }
        finally
        {
            await SetApprovalAsync(true);
        }
    }

    [TestMethod]
    public async Task ADirectorClosesDirectly()
    {
        await SetApprovalAsync(true);
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        await using var host = HostFor(await SignInAsync(director));
        var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(caseId);
        Assert.IsTrue(close.ClosesNow);
        close.Reason = "Referred to another agency.";
        close = await close.SaveAsync();
        Assert.IsTrue(close.Closed);
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual(ClosureDecisions.Approved, c.ClosureRequests.Single().Decision);
    }
}
