using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Cases and inquiries entered from MCM's paper files (HIST-1).</summary>
[TestClass]
public sealed class BackEntryTests
{
    private static async Task<Guid> CategoryAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "SELECT id FROM mcm.case_category WHERE NOT retired ORDER BY sort_order, name LIMIT 1", null));
        await s.CommitAsync();
        return id;
    }

    /// <summary>A paper number no other test uses: a day in 1999 picked at random.</summary>
    private static string PaperNumber(out DateOnly day)
    {
        day = new DateOnly(1999, 1, 1).AddDays(Random.Shared.Next(0, 364));
        return day.ToString("yy-MMdd", System.Globalization.CultureInfo.InvariantCulture) + "-" + Random.Shared.Next(10, 99);
    }

    private static async Task<T> ScalarAsync<T>(string sql, object args)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var value = await s.Connection.ExecuteScalarAsync<T>(s.Command(sql, args));
        await s.CommitAsync();
        return value!;
    }

    [TestMethod]
    public async Task ADirectorEntersAPaperCaseWithItsNumberAndDates()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var category = await CategoryAsync();
        await using (var host = HostFor(await SignInAsync(worker)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<BackEnteredCaseEdit>().PortalCreateAsync());

        await using var directorHost = HostFor(await SignInAsync(director));
        var portal = directorHost.GetDataPortal<BackEnteredCaseEdit>();
        var number = PaperNumber(out var day);

        var entry = await portal.PortalCreateAsync();
        Assert.IsFalse(entry.IsSavable, "Needs the day it opened and a category.");
        entry.Number = "24/0315/1";
        entry.OpenedOn = day.ToDateTime(TimeOnly.MinValue);
        entry.OpeningCategoryId = category;
        entry.MissingSince = day.AddDays(-2).ToDateTime(TimeOnly.MinValue);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await entry.SaveAsync(), "Not in the YY-MMDD-NN form.");
        entry.Number = "99-1340-01";
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await entry.SaveAsync(), "No such date.");
        entry.Number = "49-0101-01";
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await entry.SaveAsync(), "A day still to come.");
        entry.Number = number;
        entry.MissingSince = day.AddDays(3).ToDateTime(TimeOnly.MinValue);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await entry.SaveAsync(), "Missing after it opened.");
        entry.MissingSince = day.AddDays(-2).ToDateTime(TimeOnly.MinValue);

        entry.Number = $" {number} ";
        entry = await entry.SaveAsync();
        Assert.AreEqual(number, entry.Number);
        var c = await directorHost.GetDataPortal<CaseEdit>().PortalFetchAsync(entry.Id);
        Assert.IsTrue(c.BackEntered);
        Assert.AreEqual(day, McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(c.OpenedAt, DateTimeKind.Utc))));
        Assert.AreEqual(day, McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(c.StatusHistory.Single().ChangedAt, DateTimeKind.Utc))),
            "The status history keeps the paper date.");
        Assert.AreEqual(director, await ScalarAsync<Guid>("SELECT created_by FROM mcm.case_file WHERE id = @id", new { id = entry.Id }),
            "Who entered it and when are the row's own.");

        // The same number again, however written, is refused; with none, the next number for that day is given.
        var again = await portal.PortalCreateAsync();
        again.Number = number[..8] + "0" + number[8..];
        again.OpenedOn = day.ToDateTime(TimeOnly.MinValue);
        again.OpeningCategoryId = category;
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await again.SaveAsync());
        again.Number = null;
        again = await again.SaveAsync();
        var sequence = int.Parse(number[8..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.AreEqual($"{number[..7]}-{sequence + 1:00}", again.Number, "Numbered past the paper number on its day.");

        // The mark can't be taken away.
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => connection.ExecuteAsync(
            "UPDATE mcm.case_file SET back_entered = false WHERE id = @id", new { id = entry.Id }));
        Assert.AreEqual("23514", refused.SqlState);
    }

    [TestMethod]
    public async Task APaperCaseClosesOnItsPaperDateWithNoClosingTasks()
    {
        var director = await TestData.CreateUserAsync("director");
        var category = await CategoryAsync();
        await using var host = HostFor(await SignInAsync(director));
        var number = PaperNumber(out var day);
        var entry = await host.GetDataPortal<BackEnteredCaseEdit>().PortalCreateAsync();
        entry.Number = number;
        entry.OpenedOn = day.ToDateTime(TimeOnly.MinValue);
        entry.OpeningCategoryId = category;
        entry = await entry.SaveAsync();

        // A case worker assigned to it can't record a paper closure: that skips approval (CASE-7).
        var worker = await TestData.CreateUserAsync("case_worker");
        await host.GetDataPortal<AssignCaseWorkerCommand>().PortalExecuteAsync(entry.Id, worker, CaseAccess.Edit, true);
        await using (var workerHost = HostFor(await SignInAsync(worker)))
        {
            var asWorker = await workerHost.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(entry.Id);
            Assert.IsFalse(asWorker.CanCloseFromPaper);
            var dal = new Dal.Postgres.CaseStatusDal(TestDatabase.SessionsFor(worker));
            await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.RequestClosureAsync(
                new ClosureRequestData(entry.Id, "Located safe.", category, [], day.AddDays(3))));
        }

        var close = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(entry.Id);
        Assert.IsTrue(close.CanCloseFromPaper);
        close.Reason = "Located safe (from the paper file).";
        close.ClosedOn = day.AddDays(-1).ToDateTime(TimeOnly.MinValue);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await close.SaveAsync(), "Not before it opened.");
        close.ClosedOn = day.AddDays(40).ToDateTime(TimeOnly.MinValue);
        close = await close.SaveAsync();
        Assert.IsTrue(close.Closed);

        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(entry.Id);
        Assert.IsFalse(c.IsOpen);
        Assert.AreEqual(day.AddDays(40), McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(c.ClosedAt!.Value, DateTimeKind.Utc))));
        Assert.AreEqual(day.AddDays(40), McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(c.StatusHistory[^1].ChangedAt, DateTimeKind.Utc))));
        Assert.AreEqual(0L, await ScalarAsync<long>("SELECT count(*) FROM mcm.task WHERE case_id = @id", new { id = entry.Id }),
            "No opening tasks for a paper case, and no closing tasks for a closure long past.");

        // Reopened in the app, it closes like any other case: today, with no paper date.
        await host.GetDataPortal<ReopenCaseCommand>().PortalExecuteAsync(entry.Id, "New information.");
        var again = await host.GetDataPortal<CaseClosureEdit>().PortalCreateAsync(entry.Id);
        Assert.IsFalse(again.CanCloseFromPaper);
        again.Reason = "Located safe.";
        Assert.IsTrue(again.IsSavable, again.BrokenRulesCollection.ToString());
        again = await again.SaveAsync();
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(entry.Id);
        Assert.AreEqual(McmTime.LocalDate(DateTimeOffset.UtcNow), McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(c.ClosedAt!.Value, DateTimeKind.Utc))));
    }

    [TestMethod]
    public async Task OnlyAPaperCaseClosesOnAnEarlierDay()
    {
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var dal = new Dal.Postgres.CaseStatusDal(TestDatabase.SessionsFor(director));
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.RequestClosureAsync(
            new ClosureRequestData(caseId, "Located safe.", await CategoryAsync(), [], new DateOnly(2020, 1, 1))));
    }

    [TestMethod]
    public async Task APaperInquiryIsNumberedAndClosedOnItsDateReceived()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        var received = new DateTimeOffset(1998, 6, 15, 15, 30, 0, TimeSpan.Zero);
        inquiry.ReceivedAt = received;
        inquiry.BackEntered = true;
        inquiry.Description = "Synthetic paper inquiry.";
        inquiry.Close("Handled on the call (paper record).");
        inquiry = await inquiry.SaveAsync();
        StringAssert.StartsWith(inquiry.Number, "I-98-0615-");

        var saved = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);
        Assert.IsTrue(saved.BackEntered);
        Assert.AreEqual(received.UtcDateTime, await ScalarAsync<DateTime>("SELECT closed_at FROM mcm.inquiry WHERE id = @id", new { id = inquiry.Id }));
        Assert.AreEqual(received.UtcDateTime, await ScalarAsync<DateTime>(
            "SELECT changed_at FROM mcm.inquiry_status_history WHERE inquiry_id = @id", new { id = inquiry.Id }));

        // Correcting the date received moves the closure with it.
        saved.ReceivedAt = received.AddDays(1);
        saved = await saved.SaveAsync();
        Assert.AreEqual(received.AddDays(1).UtcDateTime, await ScalarAsync<DateTime>("SELECT closed_at FROM mcm.inquiry WHERE id = @id", new { id = inquiry.Id }));
        Assert.AreEqual(received.AddDays(1).UtcDateTime, await ScalarAsync<DateTime>(
            "SELECT changed_at FROM mcm.inquiry_status_history WHERE inquiry_id = @id", new { id = inquiry.Id }), "Its history follows too.");

        // An everyday inquiry isn't marked, and closes when it is closed.
        var today = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        today.Description = "Synthetic inquiry.";
        today = await today.SaveAsync();
        Assert.IsFalse(today.BackEntered);
    }
}
