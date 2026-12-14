using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The tip review lists (TIP-9, INQ-10) and a tip's activity log (TIP-10).</summary>
[TestClass]
public sealed class TipReviewTests
{
    private static async Task<Guid> CreateTipAsync(Guid recordedBy, int hoursAgo = 0, string status = "open")
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var tip = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip')
            INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, status, closed_at)
            SELECT @number, now(), t.id, t.id, @recordedBy, @status, CASE WHEN @status = 'closed' THEN now() END FROM t
            RETURNING id
            """, new { number = "T-R-" + Guid.NewGuid().ToString("N")[..12], recordedBy, status }));
        if (hoursAgo > 0)
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.inquiry SET recorded_at = now() - make_interval(hours => @hoursAgo) WHERE id = @tip", new { tip, hoursAgo }));
        await s.CommitAsync();
        return tip;
    }

    [TestMethod]
    public async Task UnattachedTipsGoToTheIntakeTeamAndThenToCaseWorkers()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        var fresh = await CreateTipAsync(director);
        var freshAttached = await CreateTipAsync(director);
        var old = await CreateTipAsync(director, hoursAgo: 72);
        var oldAttached = await CreateTipAsync(director, hoursAgo: 72);
        var oldClosed = await CreateTipAsync(director, hoursAgo: 72, status: "closed");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<TipCaseCommand>().PortalExecuteAsync(freshAttached, caseId, true);
            _ = await host.GetDataPortal<TipCaseCommand>().PortalExecuteAsync(oldAttached, caseId, true);
        }

        await using var workerHost = HostFor(await SignInAsync(worker));
        var newTips = (await workerHost.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.NewTips, Guid.Empty)).Select(i => i.Id).ToList();
        CollectionAssert.Contains(newTips, fresh);
        CollectionAssert.DoesNotContain(newTips, freshAttached, "an attached tip has left the intake review list");
        CollectionAssert.DoesNotContain(newTips, old);

        var unattached = (await workerHost.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.UnattachedTips, Guid.Empty)).Select(i => i.Id).ToList();
        CollectionAssert.Contains(unattached, old);
        CollectionAssert.DoesNotContain(unattached, oldAttached);
        CollectionAssert.DoesNotContain(unattached, oldClosed);
        CollectionAssert.DoesNotContain(unattached, fresh);
    }

    [TestMethod]
    public async Task ATipsActivityLogShowsWhatWasDoneWithIt()
    {
        var director = await TestData.CreateUserAsync("director");
        var intake = await TestData.CreateUserAsync("intake");
        var caseId = await TestData.CreateCaseAsync();
        var tip = await CreateTipAsync(intake);
        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<TipCaseCommand>().PortalExecuteAsync(tip, caseId, true);
            var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
            q.Tip.Verification = "corroborated";
            q.Tip.SourceProtected = true;
            _ = await q.SaveAsync();
            var a = await host.GetDataPortal<ActivityEdit>().PortalCreateForInquiryAsync(tip);
            a.TypeId = (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes)).First(t => t.Code is null).Id;
            a.Narrative = "Called the caller back.";
            _ = await a.SaveAsync();
        }

        string caseNumber;
        await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            caseNumber = await connection.ExecuteScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId }) ?? "";

        await using (var host = HostFor(await SignInAsync(director)))
        {
            var log = await host.GetDataPortal<InquiryTimeline>().PortalFetchAsync(tip);
            var titles = log.Entries.Select(e => e.Title).ToList();
            Assert.IsTrue(titles.Any(t => t.StartsWith("Recorded: Tip", StringComparison.Ordinal)), string.Join(" | ", titles));
            CollectionAssert.Contains(titles, "Attached to case " + caseNumber);
            CollectionAssert.Contains(titles, "Verification: corroborated");
            CollectionAssert.Contains(titles, "Source protected");
            Assert.IsTrue(log.Entries.Any(e => e.Kind == CaseTimelineKinds.Activity && e.Detail == "Called the caller back."));
        }

        // The intake team, in the window, sees the tip but not which case it is attached to.
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var log = await host.GetDataPortal<InquiryTimeline>().PortalFetchAsync(tip);
            Assert.IsTrue(log.Entries.Any(e => e.Title == "Attached to a case" && e.LinkId is null));
            Assert.IsFalse(log.Entries.Any(e => e.Title.Contains(caseNumber, StringComparison.Ordinal)));
        }

        await using var audit = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await audit.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE action = 'view' AND detail = 'timeline' AND @tip = ANY(record_ids)", new { tip }) >= 2);
    }

    [TestMethod]
    public async Task ATipRecordedFromACaseIsAttachedToItAsItIsSaved()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var lead = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit");
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(worker));
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        var tipType = (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes)).First(t => t.Code == InquiryValues.TypeTip);
        q.RecordForCase(caseId);
        Assert.IsFalse(q.IsValid, "recorded from a case, it must be a tip");
        q.SetType(tipType);
        Assert.IsTrue(q.IsValid);
        q.Description = "Synthetic: seen at a bus stop.";
        q = await q.SaveAsync();

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM mcm.tip_case WHERE inquiry_id = @id AND case_id = @caseId", new { id = q.Id, caseId }));
        // TIP-6: the case's people are alerted the same way.
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM mcm.alert WHERE kind = 'new_tip' AND record_id = @id AND user_id = @lead", new { id = q.Id, lead }));
    }
}
