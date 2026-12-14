using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Source-protected tips (TIP-2): who sees the caller, and where the tip stays hidden.</summary>
[TestClass]
public sealed class TipSourceTests
{
    private const string CallerName = "Sample Caller";

    /// <summary>A protected tip from a caller with a person record, past its window, attached to a case.</summary>
    private static async Task<(Guid Tip, Guid Caller, Guid Case)> ProtectedTipAsync(Guid recordedBy, bool attach = true)
    {
        var caller = await TestData.CreatePersonAsync("Sample", "Source" + Guid.NewGuid().ToString("N")[..6]);
        var caseId = await TestData.CreateCaseAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var tip = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip')
            INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, caller_name, caller_phone, caller_person_id)
            SELECT @number, now(), t.id, t.id, @recordedBy, @CallerName, '555-0100', @caller FROM t
            RETURNING id
            """, new { number = "T-S-" + Guid.NewGuid().ToString("N")[..12], recordedBy, CallerName, caller }));
        await s.Connection.ExecuteAsync(s.Command(
            "INSERT INTO mcm.inquiry_tip (inquiry_id, source_protected) VALUES (@tip, true)", new { tip }));
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.inquiry SET recorded_at = now() - interval '72 hours', description = 'Seen downtown' WHERE id = @tip", new { tip }));
        if (attach)
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.tip_case (inquiry_id, case_id, attached_by) VALUES (@tip, @caseId, @recordedBy)", new { tip, caseId, recordedBy }));
        await s.CommitAsync();
        return (tip, caller, caseId);
    }

    [TestMethod]
    public async Task OnlyEditAccessToTheTipsCaseShowsTheProtectedSource()
    {
        var director = await TestData.CreateUserAsync("director");
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var (tip, caller, caseId) = await ProtectedTipAsync(director);
        await TestData.AssignAsync(caseId, editor, "edit");
        await TestData.AssignAsync(caseId, reader, "read");

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
            Assert.IsFalse(q.SourceHidden);
            Assert.AreEqual(CallerName, q.CallerName);
            Assert.AreEqual(caller, q.CallerPersonId);
        }

        await using (var host = HostFor(await SignInAsync(reader)))
        {
            var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
            Assert.IsTrue(q.SourceHidden, "a read-only case worker sees the tip but not its source");
            Assert.IsTrue(string.IsNullOrEmpty(q.CallerName));
            Assert.IsTrue(string.IsNullOrEmpty(q.CallerPhone));
            Assert.IsNull(q.CallerPersonId);
            Assert.IsFalse(q.CanWriteProperty(InquiryEdit.CallerNameProperty));
            Assert.IsFalse(q.Tip.CanWriteProperty(TipEdit.SourceProtectedProperty), "nor may they lift the protection");

            // Not in the caller's history, nor among the caller's recent activities...
            var asCaller = await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, caller);
            Assert.IsFalse(asCaller.Any(i => i.Id == tip));
            // ...and the tip's history leaves the caller out.
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Inquiry, tip);
            Assert.IsFalse(history.Any(h => h.NewValue?.Contains(CallerName, StringComparison.Ordinal) == true
                                         || h.Field is "Caller's name, as given" or "caller_name" or "caller_phone"));
        }

        // A Director sees it, and the caller's history lists it.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var asCaller = await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.ForPerson, caller);
            Assert.IsTrue(asCaller.Any(i => i.Id == tip && !i.SourceHidden && i.CallerName == CallerName));
        }
    }

    [TestMethod]
    public async Task AnUnattachedProtectedTipShowsItsSourceToEveryCaseWorker()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var (tip, _, _) = await ProtectedTipAsync(director, attach: false);
        await using var host = HostFor(await SignInAsync(worker));
        var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
        Assert.IsFalse(q.SourceHidden);
        Assert.AreEqual(CallerName, q.CallerName);
    }

    [TestMethod]
    public async Task TheProtectionOutlivesATypeChangeAndIsNotCopiedToASecondInquiry()
    {
        var director = await TestData.CreateUserAsync("director");
        var intake = await TestData.CreateUserAsync("intake");
        var (tip, _, _) = await ProtectedTipAsync(director, attach: false);

        // INQ-9: a second inquiry from the same call doesn't carry the protected caller over.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var second = await host.GetDataPortal<InquiryEdit>().PortalCreateFromCallAsync(tip);
            Assert.IsTrue(string.IsNullOrEmpty(second.CallerName));
            Assert.IsNull(second.CallerPersonId);
        }

        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.inquiry SET type_id = (SELECT id FROM mcm.inquiry_type WHERE code = 'help_request') WHERE id = @tip", new { tip }));
            await s.CommitAsync();
        }
        // Now a help request the whole intake team sees, but still without its source.
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(tip);
            Assert.IsTrue(q.SourceHidden);
            Assert.IsTrue(string.IsNullOrEmpty(q.CallerName));

            // A case opened from it doesn't name the protected caller as its reporting party.
            var intakeRecord = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(tip);
            intakeRecord.Decision = IntakeDecisions.Accept;
            intakeRecord.Reason = "Meets MCM's criteria.";
            await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
            {
                intakeRecord.OpeningCategoryId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                    "SELECT id FROM mcm.case_category WHERE NOT retired ORDER BY sort_order, name LIMIT 1", null));
                await s.CommitAsync();
            }
            intakeRecord.MissingSince = DateTime.Today.AddDays(-3);
            intakeRecord.ReportedOn = DateTime.Today.AddDays(-2);
            intakeRecord = await intakeRecord.SaveAsync();
            await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
            Assert.AreEqual(0, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM mcm.case_participant WHERE case_id = @caseId AND role = 'reporting_party'", new { caseId = intakeRecord.CaseId }));
        }
    }
}
