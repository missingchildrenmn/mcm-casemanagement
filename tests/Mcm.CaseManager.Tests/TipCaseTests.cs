using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Tips attached to cases (TIP-5 to TIP-8, TIP-12, TIP-13) and the new-tip alert (TIP-6, HOME-4).</summary>
[TestClass]
public sealed class TipCaseTests
{
    private static int counter;

    private static async Task<Guid> CreateInquiryAsync(Guid recordedBy, string type = "tip", int hoursAgo = 0)
    {
        var n = Interlocked.Increment(ref counter);
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = @type)
            INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, about_name)
            SELECT @number, now(), t.id, t.id, @recordedBy, 'Sample Subject' FROM t
            RETURNING id
            """, new { type, number = $"T-T-{Guid.NewGuid():N}"[..16] + n, recordedBy }));
        if (hoursAgo > 0)
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.inquiry SET recorded_at = now() - make_interval(hours => @hoursAgo) WHERE id = @id", new { id, hoursAgo }));
        await s.CommitAsync();
        return id;
    }

    private static Task<TipCaseCommand> AttachAsync(Csla.Testing.CslaTestHost host, Guid tip, Guid caseId, bool attach = true)
        => host.GetDataPortal<TipCaseCommand>().PortalExecuteAsync(tip, caseId, attach);

    [TestMethod]
    public async Task TheIntakeTeamAttachesATipToAnyCaseInItsWindowAndTheCaseIsAlerted()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var lead = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        var tip = await CreateInquiryAsync(intake);

        await using (var host = HostFor(await SignInAsync(intake)))
        {
            _ = await AttachAsync(host, tip, caseId);
            _ = await AttachAsync(host, tip, caseId);   // again: nothing more
            var cases = await host.GetDataPortal<TipCases>().PortalFetchAsync(tip);
            var shown = cases.Cases.Single();
            Assert.AreEqual(caseId, shown.CaseId);
            Assert.IsFalse(shown.CanSee, "the intake member sees the number, not the case");
            Assert.IsTrue(shown.CanDetach);
        }

        // TIP-6: the lead and the Director are alerted, and the lead has a task to review it.
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
            var alert = alerts.Single(a => a.Kind == AlertKinds.NewTip && a.RecordId == tip);
            Assert.IsNotNull(alert.RecordLabel);
        }
        await using (var host = HostFor(await SignInAsync(director)))
            Assert.IsTrue((await host.GetDataPortal<AlertList>().PortalFetchAsync()).Any(a => a.Kind == AlertKinds.NewTip && a.RecordId == tip));
        await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM mcm.task WHERE inquiry_id = @tip AND owner_user_id = @lead AND status = 'open'", new { tip, lead }));
            Assert.AreEqual(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM mcm.alert WHERE record_id = @tip AND user_id = @outsider", new { tip, outsider }));
        }

        // After the window it is case content: the lead sees it, another case worker doesn't, nor the intake team.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.inquiry SET recorded_at = now() - interval '49 hours' WHERE id = @tip", new { tip }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(lead)))
            _ = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
        await using (var host = HostFor(await SignInAsync(outsider)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(() => host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip));
        await using (var host = HostFor(await SignInAsync(intake)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(() => host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip));
    }

    [TestMethod]
    public async Task AfterTheWindowOnlyEditAccessToTheCaseOrADirectorAttaches()
    {
        var reader = await TestData.CreateUserAsync("case_worker");
        var editor = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var otherCase = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        var tip = await CreateInquiryAsync(editor, hoursAgo: 72);

        await using (var host = HostFor(await SignInAsync(reader)))
        {
            // An unattached tip is seen by every case worker after the window (TIP-9, TIP-12)...
            _ = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
            // ...but read-only access to the case isn't enough to attach it.
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(() => AttachAsync(host, tip, caseId));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            _ = await AttachAsync(host, tip, caseId);
            // Not to a case they have no edit access to.
            await Assert.ThrowsExactlyAsync<DataPortalException>(() => AttachAsync(host, tip, otherCase));
        }
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await AttachAsync(host, tip, otherCase);

        // TIP-13: the editor sees their case's number and that there is one other.
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var cases = await host.GetDataPortal<TipCases>().PortalFetchAsync(tip);
            Assert.AreEqual(caseId, cases.Cases.Single().CaseId);
            Assert.AreEqual(1, cases.OtherCases);
            // And may detach it from their own case (TIP-8), which the change log keeps.
            _ = await AttachAsync(host, tip, caseId, attach: false);
        }
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.change_log WHERE table_name = 'mcm.tip_case' AND operation = 'delete' AND old_values ->> 'inquiry_id' = @tip",
            new { tip = tip.ToString() }));
    }

    [TestMethod]
    public async Task OnlyATipIsAttachedToACase()
    {
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var help = await CreateInquiryAsync(director, type: "help_request");
        await using var host = HostFor(await SignInAsync(director));
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(() => AttachAsync(host, help, caseId));
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task ADirectorTakingPartInTheCaseDoesNotSeeItsTips()
    {
        var director = await TestData.CreateUserAsync("director");
        var other = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var personId = await TestData.CreatePersonAsync("Sample", "Relative" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @personId WHERE id = @director", new { personId, director }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseId, @personId, 'relative')", new { caseId, personId }));
            await s.CommitAsync();
        }
        var tip = await CreateInquiryAsync(other, hoursAgo: 72);

        await using (var host = HostFor(await SignInAsync(director)))
        {
            // TEAM-11: not to their own case...
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(() => AttachAsync(host, tip, caseId));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        await using (var host = HostFor(await SignInAsync(other)))
            _ = await AttachAsync(host, tip, caseId);
        // ...and once it is about their case, the tip is out of their sight.
        await using (var host = HostFor(await SignInAsync(director)))
            await Assert.ThrowsExactlyAsync<DataPortalException>(() => host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip));
    }

    [TestMethod]
    public async Task DetachingCancelsTheReviewTaskOfALeadWhoNoLongerSeesTheTip()
    {
        var lead = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var otherCase = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        var tip = await CreateInquiryAsync(director, hoursAgo: 72);
        await using var host = HostFor(await SignInAsync(director));
        _ = await AttachAsync(host, tip, otherCase);
        _ = await AttachAsync(host, tip, caseId);
        _ = await AttachAsync(host, tip, caseId);   // again: no second task
        // Still on the other case: the lead no longer sees the tip, so their task is cancelled.
        _ = await AttachAsync(host, tip, caseId, attach: false);
        _ = await AttachAsync(host, tip, caseId);

        // The first was cancelled when the tip was detached; attaching again asks again.
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var statuses = (await connection.QueryAsync<string>(
            "SELECT status FROM mcm.task WHERE inquiry_id = @tip AND owner_user_id = @lead ORDER BY created_at", new { tip, lead })).ToList();
        CollectionAssert.AreEqual(new[] { "cancelled", "open" }, statuses);
    }

    [TestMethod]
    public async Task AnAttachedTipStaysATip()
    {
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        var tip = await CreateInquiryAsync(director);
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await AttachAsync(host, tip, caseId);

        // Another type would put the case's tip back in front of the whole intake team.
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var ex = await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(() => s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.inquiry SET type_id = (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request') WHERE id = @tip", new { tip })));
        Assert.AreEqual("23514", ex.SqlState);
    }
}
