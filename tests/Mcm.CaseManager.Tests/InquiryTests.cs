using System.Text.RegularExpressions;
using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Inquiries (INQ-1 to INQ-5, INQ-7 to INQ-10, TIP-1) and activities (ACT-1, ACT-3) through the
/// business layer and the real database.
/// </summary>
[TestClass]
public sealed partial class InquiryTests
{
    private static int dayCounter;

    /// <summary>A received date no other test uses, so inquiry numbers can be checked exactly.</summary>
    private static DateTimeOffset UniqueDay()
    {
        var n = Interlocked.Increment(ref dayCounter);
        return new DateTimeOffset(2019, 1, 1, 18, 0, 0, TimeSpan.Zero).AddDays(n * 3 + Random.Shared.Next(0, 2));
    }

    internal static async Task<InquiryEdit> NewInquiryAsync(CslaTestHost host, string? typeCode = null)
    {
        var inquiry = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        if (typeCode is not null)
        {
            var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes);
            inquiry.SetType(types.FindCode(typeCode)!);
        }
        return inquiry;
    }

    [TestMethod]
    public async Task AnInquiryNeedsOnlyItsTimeAndGetsANumber()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var day = UniqueDay();

        var first = await NewInquiryAsync(host);
        first.ReceivedAt = day;
        Assert.IsTrue(first.IsSavable, first.BrokenRulesCollection.ToString());
        first = await first.SaveAsync();

        var second = await NewInquiryAsync(host);
        second.ReceivedAt = day.AddHours(1);
        second = await second.SaveAsync();

        var local = McmTime.ToLocal(day);
        var prefix = $"I-{local:yy}-{local:MMdd}";
        Assert.AreEqual(prefix + "-01", first.Number);
        Assert.AreEqual(prefix + "-02", second.Number);
        Assert.AreEqual("Not yet classified", first.FirstTypeName);
    }

    [TestMethod]
    public async Task NewInquiriesAreNumberedByTheDayInMinnesota()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host);
        // 03:30 UTC on March 3 is still March 2 in Minnesota.
        inquiry.ReceivedAt = new DateTimeOffset(2017, 3, 3, 3, 30, 0, TimeSpan.Zero);
        inquiry = await inquiry.SaveAsync();
        Assert.StartsWith("I-17-0302-", inquiry.Number);
        Assert.IsTrue(NumberFormat().IsMatch(inquiry.Number), inquiry.Number);
    }

    [GeneratedRegex(@"^I-\d{2}-\d{4}-\d{2,}$")]
    private static partial Regex NumberFormat();

    [TestMethod]
    public async Task ATimeInTheFutureIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host);
        inquiry.ReceivedAt = DateTimeOffset.UtcNow.AddHours(2);
        Assert.IsFalse(inquiry.IsValid);
    }

    /// <summary>INQ-2: changing the type keeps every tab's details, and the first type is remembered.</summary>
    [TestMethod]
    public async Task ChangingTheTypeLosesNothing()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes);
        var inquiry = await NewInquiryAsync(host, InquiryValues.TypeHelpRequest);
        inquiry.CallerName = "Synthetic Caller";
        inquiry.HelpRequest.Priority = "urgent";
        inquiry.HelpRequest.LastContact = "Saw her at the bus stop on Friday";
        inquiry.HelpRequest.LastContactSource = "caller";
        inquiry = await inquiry.SaveAsync();

        inquiry.SetType(types.FindCode(InquiryValues.TypeTip)!);
        inquiry.Tip.InformationWhere = "Near a gas station";
        inquiry = await inquiry.SaveAsync();

        var fetched = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);
        Assert.AreEqual(InquiryValues.TypeTip, fetched.TypeCode);
        Assert.AreEqual("Help request", fetched.FirstTypeName);
        Assert.AreEqual("urgent", fetched.HelpRequest.Priority);
        Assert.AreEqual("caller", fetched.HelpRequest.LastContactSource);
        Assert.AreEqual("Near a gas station", fetched.Tip.InformationWhere);
        Assert.AreEqual("unverified", fetched.Tip.Verification);
    }

    [TestMethod]
    public async Task UntouchedTabsAreNotStored()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host);
        inquiry.Description = "Asked about our services.";
        inquiry = await inquiry.SaveAsync();

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(0L, await connection.ExecuteScalarAsync<long>(
            "SELECT (SELECT count(*) FROM mcm.inquiry_help_request WHERE inquiry_id = @id) + (SELECT count(*) FROM mcm.inquiry_tip WHERE inquiry_id = @id)",
            new { id = inquiry.Id }));

        // A tab filled in later is stored then.
        inquiry.HelpRequest.EvidenceStatus = "Police report filed";
        inquiry = await inquiry.SaveAsync();
        Assert.AreEqual(1L, await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM mcm.inquiry_help_request WHERE inquiry_id = @id", new { id = inquiry.Id }));
    }

    /// <summary>INQ-8: closing and reopening are recorded, with reasons.</summary>
    [TestMethod]
    public async Task ClosingAndReopeningAreRecorded()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host, InquiryValues.TypeHelpRequest);
        inquiry = await inquiry.SaveAsync();

        inquiry.HelpRequest.Disposition = "insufficient_information";
        inquiry.Close("Not enough to act on");
        inquiry = await inquiry.SaveAsync();
        Assert.IsTrue(inquiry.IsClosed);

        inquiry.Reopen("Caller phoned back with a police report number");
        inquiry = await inquiry.SaveAsync();

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var history = (await connection.QueryAsync<(string? From, string To, string? Reason)>(
            "SELECT from_status, to_status, reason FROM mcm.inquiry_status_history WHERE inquiry_id = @id ORDER BY changed_at, id",
            new { id = inquiry.Id })).ToList();
        Assert.HasCount(3, history);
        Assert.AreEqual((null, "open", null), history[0]);
        Assert.AreEqual(("open", "closed", "Not enough to act on"), history[1]);
        Assert.AreEqual(("closed", "open", "Caller phoned back with a police report number"), history[2]);
    }

    /// <summary>INQ-8: closing or reopening without a reason, or closing a closed inquiry, is refused.</summary>
    [TestMethod]
    public async Task ClosingOrReopeningNeedsAReason()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host, InquiryValues.TypeHelpRequest);
        inquiry = await inquiry.SaveAsync();

        Assert.ThrowsExactly<ArgumentException>(() => inquiry.Close("  "));
        Assert.IsFalse(inquiry.IsClosed);
        inquiry.Close("Not enough to act on");
        inquiry = await inquiry.SaveAsync();

        Assert.ThrowsExactly<ArgumentException>(() => inquiry.Reopen(null));
        Assert.IsTrue(inquiry.IsClosed);
        Assert.ThrowsExactly<InvalidOperationException>(() => inquiry.Close("Closed twice"));
    }

    /// <summary>INQ-9: a second inquiry from the same call is linked and keeps the caller.</summary>
    [TestMethod]
    public async Task ASecondInquiryFromTheSameCallIsLinked()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var first = await NewInquiryAsync(host, InquiryValues.TypeHelpRequest);
        first.CallerName = "Synthetic Parent";
        first.CallerPhone = "651-555-0123";
        first = await first.SaveAsync();

        var second = await host.GetDataPortal<InquiryEdit>().PortalCreateFromCallAsync(first.Id);
        Assert.AreEqual("Synthetic Parent", second.CallerName);
        Assert.AreEqual(first.ReceivedAt, second.ReceivedAt);
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes);
        second.SetType(types.FindCode(InquiryValues.TypeTip)!);
        second = await second.SaveAsync();

        var reloadedFirst = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(first.Id);
        Assert.AreEqual(second.Id, reloadedFirst.Linked.Single().Id);
        var reloadedSecond = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(second.Id);
        Assert.AreEqual(first.Id, reloadedSecond.Linked.Single().Id);
    }

    [TestMethod]
    public async Task AStaleCopyIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await (await NewInquiryAsync(host)).SaveAsync();
        var a = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);
        var b = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);
        a.Description = "First";
        a = await a.SaveAsync();
        b.HelpRequest.Priority = "low";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => b.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
        Assert.AreEqual("First", a.Description);
    }

    [TestMethod]
    [DataRow("administrator")]
    [DataRow("reporter")]
    public async Task RolesWithoutRecordAccessCantSeeInquiries(string role)
    {
        var intake = await TestData.CreateUserAsync("intake");
        Guid id;
        await using (var host = HostFor(await SignInAsync(intake)))
            id = (await (await NewInquiryAsync(host)).SaveAsync()).Id;

        var user = await TestData.CreateUserAsync(role);
        await using var other = HostFor(await SignInAsync(user));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => other.GetDataPortal<InquiryEdit>().PortalFetchAsync(id));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => other.GetDataPortal<InquiryEdit>().PortalCreateAsync());
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => other.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.Recent, Guid.Empty));
    }

    /// <summary>
    /// TIP-12: the intake team sees a tip for the intake window after it was recorded; after
    /// that, case workers and Directors do.
    /// </summary>
    [TestMethod]
    public async Task TheIntakeTeamSeesATipOnlyDuringTheIntakeWindow()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var worker = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        Guid tipId, questionId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            tipId = (await (await NewInquiryAsync(host, InquiryValues.TypeTip)).SaveAsync()).Id;
            questionId = (await (await NewInquiryAsync(host, "question")).SaveAsync()).Id;
            Assert.AreEqual(tipId, (await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tipId)).Id);
        }

        // Three days later.
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
            await owner.ExecuteAsync("UPDATE mcm.inquiry SET recorded_at = recorded_at - interval '72 hours' WHERE id IN (@tipId, @questionId)",
                new { tipId, questionId });

        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tipId));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
            // Other inquiries stay visible to the intake team.
            Assert.AreEqual(questionId, (await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(questionId)).Id);
        }
        await using (var host = HostFor(await SignInAsync(worker)))
            Assert.AreEqual(tipId, (await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tipId)).Id);
        await using (var host = HostFor(await SignInAsync(director)))
            Assert.AreEqual(tipId, (await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tipId)).Id);
    }

    /// <summary>
    /// Making an old inquiry a tip would put it out of the intake team's reach (TIP-12), so an
    /// intake-only user is told so and nothing is saved.
    /// </summary>
    [TestMethod]
    public async Task IntakeCantTurnAnOldInquiryIntoATip()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var id = (await (await NewInquiryAsync(host)).SaveAsync()).Id;
        await using (var owner = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString))
            await owner.ExecuteAsync("UPDATE mcm.inquiry SET recorded_at = recorded_at - interval '72 hours' WHERE id = @id", new { id });

        var inquiry = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes);
        inquiry.SetType(types.FindCode(InquiryValues.TypeTip)!);
        inquiry.Tip.InformationWhere = "Somewhere";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => inquiry.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        var stored = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
        Assert.AreEqual(InquiryValues.TypeUnclassified, stored.TypeCode);
        Assert.IsTrue(stored.Tip.IsEmpty);
    }

    [TestMethod]
    public async Task ATabTypedInAndClearedAgainIsNotStored()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await (await NewInquiryAsync(host)).SaveAsync();
        inquiry = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);
        inquiry.HelpRequest.EvidenceStatus = "typed";
        inquiry.HelpRequest.EvidenceStatus = null;
        inquiry.Description = "Changed";
        inquiry = await inquiry.SaveAsync();

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(0L, await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM mcm.inquiry_help_request WHERE inquiry_id = @id", new { id = inquiry.Id }));
    }

    [TestMethod]
    public async Task ReviewListsShowWhatNeedsAttention()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var unclassified = (await (await NewInquiryAsync(host)).SaveAsync()).Id;
        var help = (await (await NewInquiryAsync(host, InquiryValues.TypeHelpRequest)).SaveAsync()).Id;
        var tip = (await (await NewInquiryAsync(host, InquiryValues.TypeTip)).SaveAsync()).Id;

        async Task<List<Guid>> ListAsync(InquiryListKind kind)
            => [.. (await host.GetDataPortal<InquiryList>().PortalFetchAsync(kind, Guid.Empty)).Select(i => i.Id)];

        CollectionAssert.Contains(await ListAsync(InquiryListKind.Unclassified), unclassified);
        CollectionAssert.DoesNotContain(await ListAsync(InquiryListKind.Unclassified), help);
        CollectionAssert.Contains(await ListAsync(InquiryListKind.OpenHelpRequests), help);
        CollectionAssert.Contains(await ListAsync(InquiryListKind.NewTips), tip);
        CollectionAssert.IsSubsetOf(new[] { unclassified, help, tip }, await ListAsync(InquiryListKind.MyOpen));
    }

    /// <summary>HOME-1: a person's inquiries, as caller or as the subject of a help request.</summary>
    [TestMethod]
    public async Task APersonsHistoryShowsTheirInquiries()
    {
        var person = await TestData.CreatePersonAsync("Ottoline", "Marchbanks");
        var subject = await TestData.CreatePersonAsync("Pim", "Marchbanks");
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await NewInquiryAsync(host, InquiryValues.TypeHelpRequest);
        inquiry.SetCallerPerson(person, "Ottoline Marchbanks");
        inquiry.HelpRequest.SetSubject(subject, "Pim Marchbanks");
        inquiry = await inquiry.SaveAsync();

        var asCaller = await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, person);
        Assert.AreEqual("caller", asCaller.Single().PersonRole);
        var asSubject = await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, subject);
        Assert.AreEqual("subject", asSubject.Single().PersonRole);
        Assert.AreEqual(inquiry.Id, asSubject.Single().Id);
    }

    [TestMethod]
    public async Task ActivitiesAreRecordedAndCorrectedButNeverDeleted()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await (await NewInquiryAsync(host)).SaveAsync();
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes);

        var activity = await host.GetDataPortal<ActivityEdit>().PortalCreateForInquiryAsync(inquiry.Id);
        Assert.IsFalse(activity.IsValid, "type is required");
        activity.TypeId = types.First().Id;
        activity.DurationMinutes = 20;
        activity.Narrative = "Returned the call; left a message.";
        activity.InformationSource = "caller";
        activity = await activity.SaveAsync();

        activity.Narrative = "Returned the call; spoke with the caller.";
        activity = await activity.SaveAsync();

        var list = await host.GetDataPortal<ActivityList>().PortalFetchAsync(inquiry.Id, false);
        Assert.AreEqual("Returned the call; spoke with the caller.", list.Single().Narrative);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var deleteEx = await Assert.ThrowsAsync<Npgsql.PostgresException>(
            () => connection.ExecuteAsync("DELETE FROM mcm.activity WHERE id = @id", new { id = activity.Id }));
        Assert.AreEqual("42501", deleteEx.SqlState);
        var earlier = await connection.ExecuteScalarAsync<string>(
            "SELECT old_values->>'narrative' FROM audit.change_log WHERE table_name = 'mcm.activity' AND record_id = @id AND operation = 'update'",
            new { id = activity.Id });
        Assert.AreEqual("Returned the call; left a message.", earlier);
    }

    [TestMethod]
    public async Task AnActivityInTheFutureIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await (await NewInquiryAsync(host)).SaveAsync();
        var activity = await host.GetDataPortal<ActivityEdit>().PortalCreateForInquiryAsync(inquiry.Id);
        activity.TypeId = (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes)).First().Id;
        activity.OccurredAt = DateTimeOffset.UtcNow.AddDays(1);
        Assert.IsFalse(activity.IsValid);
    }

    [TestMethod]
    public async Task ViewingAnInquiryIsAccessLoggedAndShowsInRecentlyViewed()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiry = await (await NewInquiryAsync(host)).SaveAsync();
        await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(inquiry.Id);

        var recent = await host.GetDataPortal<RecentViewList>().PortalFetchAsync();
        var item = recent.Single(r => r.RecordId == inquiry.Id);
        Assert.AreEqual("inquiry", item.RecordType);
        Assert.StartsWith(inquiry.Number, item.Label);
    }
}
