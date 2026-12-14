using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Intakes and the case record (INQ-6, CASE-1 to CASE-3, CASE-7, CASE-8, CASE-12, CASE-26) and
/// the assignment warnings (TEAM-6, TEAM-21, TEAM-25).
/// </summary>
[TestClass]
public sealed class CaseTests
{
    private static int inquiryCounter;

    /// <summary>A synthetic inquiry of the given type, written directly.</summary>
    private static async Task<Guid> CreateInquiryAsync(Guid recordedBy, string type = "help_request", string? policeCaseNumber = null)
    {
        var n = Interlocked.Increment(ref inquiryCounter);
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = @type)
            INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, about_name, police_agency, police_case_number)
            SELECT @number, now(), t.id, t.id, @recordedBy, 'Sample Subject', 'Example County Sheriff', @policeCaseNumber FROM t
            RETURNING id
            """, new { type, number = $"T-I-{Guid.NewGuid():N}"[..16] + n, recordedBy, policeCaseNumber }));
        await s.CommitAsync();
        return id;
    }

    private static async Task<Guid> FirstCategoryAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "SELECT id FROM mcm.case_category WHERE NOT retired ORDER BY sort_order, name LIMIT 1", null));
        await s.CommitAsync();
        return id;
    }

    private static async Task<IntakeEdit> AcceptAsync(CslaTestHost host, Guid inquiryId)
    {
        var intake = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);
        Assert.IsNull(intake.CaseNumber);
        Assert.IsNull(intake.CaseId);
        intake.Decision = IntakeDecisions.Accept;
        intake.Reason = "Meets MCM's criteria.";
        intake.OpeningCategoryId = await FirstCategoryAsync();
        intake.MissingSince = DateTime.Today.AddDays(-3);
        intake.ReportedOn = DateTime.Today.AddDays(-2);
        return await intake.SaveAsync();
    }

    [TestMethod]
    public async Task AcceptingAnIntakeOpensANumberedCaseOnce()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        var inquiryId = await CreateInquiryAsync(intakeUser);
        await using var host = HostFor(await SignInAsync(intakeUser));

        var intake = await AcceptAsync(host, inquiryId);
        Assert.IsNotNull(intake.CaseId);
        // YY-MMDD-NN for today in MCM's time zone (CASE-2).
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        Assert.MatchesRegex($"^{today:yy}-{today:MMdd}-[0-9]{{2,}}$", intake.CaseNumber!);

        // The intake team can't open the case (CASE-8); a Director can, with the intake's details.
        await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () => await host.GetDataPortal<CaseEdit>().PortalFetchAsync(intake.CaseId!.Value));
        await using var directorHost = HostFor(await SignInAsync(director));
        var c = await directorHost.GetDataPortal<CaseEdit>().PortalFetchAsync(intake.CaseId!.Value);
        Assert.AreEqual(intake.CaseNumber, c.Number);
        Assert.IsTrue(c.IsOpen);
        Assert.AreEqual(c.OpeningCategory, c.CurrentCategory);
        Assert.AreEqual(DateTime.Today.AddDays(-3), c.MissingSince);
        Assert.AreEqual(inquiryId, c.InquiryId);
        Assert.HasCount(1, c.StatusHistory);
        Assert.AreEqual("open", c.StatusHistory[0].ToStatus);
        Assert.IsEmpty(c.Assignments);
        await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM audit.access_log WHERE user_id = @director AND record_type = 'case' AND case_id = @caseId",
                new { director, caseId = c.Id }));
        }

        // The same help request can't open a second case.
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await AcceptAsync(host, inquiryId));

        // The inquiry lists its intake with the case number.
        var intakes = await host.GetDataPortal<IntakeList>().PortalFetchAsync(inquiryId);
        Assert.AreEqual(intake.CaseNumber, intakes.Single().CaseNumber);
    }

    [TestMethod]
    public async Task CasesOpenedAtOnceGetDifferentNumbersInOrder()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        var inquiries = new List<Guid>();
        for (var i = 0; i < 6; i++)
            inquiries.Add(await CreateInquiryAsync(intakeUser));
        var dal = TestDatabase.DalFor(intakeUser);
        var category = await FirstCategoryAsync();
        var results = await Task.WhenAll(inquiries.Select(id => new Mcm.CaseManager.Dal.Postgres.IntakeDal(TestDatabase.SessionsFor(intakeUser))
            .RecordAsync(new IntakeData(id, IntakeDecisions.Accept, "Accepted.", null, null, category, null, null))));
        var numbers = results.Select(r => r.CaseNumber!).ToList();
        Assert.HasCount(6, numbers.Distinct());
        var sequences = numbers.Select(n => int.Parse(n.Split('-')[2], System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        // Consecutive: nothing skipped, nothing reused.
        CollectionAssert.AreEqual(Enumerable.Range(sequences[0], 6).ToList(), sequences);
        _ = dal;
    }

    [TestMethod]
    public async Task DeclinesAndReferralsAreRecordedWithoutACase()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        var inquiryId = await CreateInquiryAsync(intakeUser);
        await using var host = HostFor(await SignInAsync(intakeUser));

        var refer = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);
        refer.Decision = IntakeDecisions.Refer;
        refer.Reason = "Out of MCM's area.";
        Assert.IsFalse(refer.IsSavable, "A referral says where to.");
        refer.ReferredTo = "Example Regional Agency";
        refer = await refer.SaveAsync();
        Assert.IsNull(refer.CaseId);

        var decline = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);
        decline.Decision = IntakeDecisions.Decline;
        Assert.IsFalse(decline.IsSavable, "A decision needs its reason.");
        decline.Reason = "Located before intake.";
        decline = await decline.SaveAsync();

        var list = await host.GetDataPortal<IntakeList>().PortalFetchAsync(inquiryId);
        CollectionAssert.AreEqual(new[] { IntakeDecisions.Refer, IntakeDecisions.Decline }, list.Select(x => x.Decision).ToArray());
        Assert.AreEqual("Example Regional Agency", list[0].ReferredTo);
    }

    [TestMethod]
    public async Task OnlyTheIntakeTeamRecordsIntakesAndOnlyForHelpRequests()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        // A case worker inherits every intake ability (McmRoles.Expand), so use a Reporter.
        var caseWorker = await TestData.CreateUserAsync("reporter");
        var helpRequest = await CreateInquiryAsync(intakeUser);
        var tip = await CreateInquiryAsync(intakeUser, "tip");

        await using (var workerHost = HostFor(await SignInAsync(caseWorker)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(
                async () => await workerHost.GetDataPortal<IntakeEdit>().PortalCreateAsync(helpRequest));
        }
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await new Mcm.CaseManager.Dal.Postgres.IntakeDal(TestDatabase.SessionsFor(caseWorker))
            .RecordAsync(new IntakeData(helpRequest, IntakeDecisions.Decline, "x", null, null, null, null, null)));

        await using var host = HostFor(await SignInAsync(intakeUser));
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(tip));
    }

    [TestMethod]
    public async Task TheOpeningCategoryNeverChanges()
    {
        var caseId = await TestData.CreateCaseAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var other = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "INSERT INTO mcm.case_category (name) VALUES (@name) RETURNING id", new { name = "Test category " + Guid.NewGuid().ToString("N")[..8] }));
        // The current category can change (with a reason, CASE-14); the opening one can't (CASE-12).
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.case_file SET current_category_id = @other WHERE id = @caseId", new { other, caseId }));
        var ex = await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () => await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_file SET opening_category_id = @other WHERE id = @caseId", new { other, caseId })));
        Assert.AreEqual("23514", ex.SqlState);
    }
    [TestMethod]
    public async Task ACaseNumberCantBeChanged()
    {
        var caseId = await TestData.CreateCaseAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var ex = await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () => await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_file SET number = number || 'X' WHERE id = @caseId", new { caseId })));
        Assert.AreEqual("23514", ex.SqlState);
    }

    [TestMethod]
    public async Task DirectorsAssignCaseWorkersAndTheCaseAlwaysHasALead()
    {
        var director = await TestData.CreateUserAsync("director");
        var first = await TestData.CreateUserAsync("case_worker");
        var second = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await using var host = HostFor(await SignInAsync(director));
        var assign = host.GetDataPortal<AssignCaseWorkerCommand>();

        // A read-only assignment never becomes the lead; the first edit assignment does (CASE-26).
        await assign.PortalExecuteAsync(caseId, reader, CaseAccess.Read, false);
        var firstId = (await assign.PortalExecuteAsync(caseId, first, CaseAccess.Edit, false)).AssignmentId;
        var secondId = (await assign.PortalExecuteAsync(caseId, second, CaseAccess.Edit, false)).AssignmentId;
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual(firstId, c.Assignments.Lead!.Id);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await assign.PortalExecuteAsync(caseId, second, CaseAccess.Edit, false));

        // Assigned case workers see it, with their access.
        await using (var readerHost = HostFor(await SignInAsync(reader)))
        {
            var seen = await readerHost.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.IsFalse(seen.CanEdit);
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(
                async () => await readerHost.GetDataPortal<SetLeadCommand>().PortalExecuteAsync(caseId, secondId));
        }

        // Removing the lead needs the new lead in the same step, with edit access.
        var end = host.GetDataPortal<EndAssignmentCommand>();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await end.PortalExecuteAsync(caseId, firstId, Guid.Empty));
        var readerAssignment = c.Assignments.Single(a => a.UserId == reader).Id;
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await end.PortalExecuteAsync(caseId, firstId, readerAssignment));
        await end.PortalExecuteAsync(caseId, firstId, secondId);
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual(secondId, c.Assignments.Lead!.Id);
        // Kept, with its end, not deleted (CASE-8).
        Assert.IsNotNull(c.Assignments.Single(a => a.Id == firstId).EndedAt);

        // The ended case worker no longer sees it.
        await using (var firstHost = HostFor(await SignInAsync(first)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await firstHost.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId));
        }

        // The lead keeps edit access; a Director can move the lead.
        await Assert.ThrowsExactlyAsync<DataPortalException>(
            async () => await host.GetDataPortal<SetAssignmentAccessCommand>().PortalExecuteAsync(caseId, secondId, CaseAccess.Read));
        await host.GetDataPortal<SetAssignmentAccessCommand>().PortalExecuteAsync(caseId, readerAssignment, CaseAccess.Edit);
        await host.GetDataPortal<SetLeadCommand>().PortalExecuteAsync(caseId, readerAssignment);
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.AreEqual(reader, c.Assignments.Lead!.UserId);
        Assert.AreEqual(1, c.Assignments.Count(a => a.IsLead));
    }

    [TestMethod]
    public async Task OnlyEditAccessChangesTheKeyDates()
    {
        var director = await TestData.CreateUserAsync("director");
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");

        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            c.MissingSince = new DateTime(2026, 11, 1);
            c.ReportedOn = new DateTime(2026, 10, 30);
            Assert.IsFalse(c.IsSavable, "Reported before missing.");
            c.ReportedOn = new DateTime(2026, 11, 2);
            c.LocatedOn = new DateTime(2026, 11, 20);
            c = await c.SaveAsync();
            Assert.AreEqual(new DateTime(2026, 11, 20), c.LocatedOn);
        }

        await using (var host = HostFor(await SignInAsync(reader)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            Assert.AreEqual(new DateTime(2026, 11, 1), c.MissingSince);
            c.LocatedOn = new DateTime(2026, 11, 21);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await c.SaveAsync());
        }
        _ = director;
    }

    [TestMethod]
    public void AssignmentWarningsCoverScreeningAndCompliance()
    {
        var person = Guid.NewGuid();
        // TEAM-21: a screening that isn't current.
        var standing = new List<ScreeningOverviewRowData>
        {
            new(person, "Sample Volunteer", Guid.NewGuid(), "Background check", ScreeningStanding.Expired, null, null, 2, true),
        };
        // TEAM-25: a position's requirement that isn't current.
        var compliance = new List<ComplianceRowData>
        {
            new(person, "Sample Volunteer", Guid.NewGuid(), "Case worker", Guid.NewGuid(), "Trauma-informed care", TrainingStatus.Expired, null, null, false),
        };
        var warnings = AssignmentCandidateList.WarningsFor(person, standing, compliance).Split('\n');
        Assert.HasCount(2, warnings);
        StringAssert.Contains(warnings[0], "Background check is expired");
        StringAssert.Contains(warnings[1], "Trauma-informed care (Case worker)");

        Assert.AreEqual(string.Empty, AssignmentCandidateList.WarningsFor(person,
            [new(person, "Sample Volunteer", Guid.NewGuid(), "Background check", ScreeningStanding.Current, null, null, 2, false)],
            [new(person, "Sample Volunteer", Guid.NewGuid(), "Case worker", Guid.NewGuid(), "Trauma-informed care", TrainingStatus.Current, null, null, true)]));
        StringAssert.Contains(AssignmentCandidateList.WarningsFor(person, [], []), "No screening");
        StringAssert.Contains(AssignmentCandidateList.WarningsFor(null, [], []), "No team record");
    }

    [TestMethod]
    public async Task OnlyDirectorsSeeAssignmentChoices()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var candidates = await host.GetDataPortal<AssignmentCandidateList>().PortalFetchAsync(caseId);
            Assert.IsTrue(candidates.Any(c => c.UserId == worker && !c.IsAssigned));
        }
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(
                async () => await host.GetDataPortal<AssignmentCandidateList>().PortalFetchAsync(caseId));
        }
    }

    [TestMethod]
    public async Task AllowingEditGivesALeadlessCaseItsLeadAndOnlyCaseWorkersAreAssigned()
    {
        var director = await TestData.CreateUserAsync("director");
        var worker = await TestData.CreateUserAsync("case_worker");
        var reporter = await TestData.CreateUserAsync("reporter");
        var caseId = await TestData.CreateCaseAsync();
        await using var host = HostFor(await SignInAsync(director));

        var id = (await host.GetDataPortal<AssignCaseWorkerCommand>().PortalExecuteAsync(caseId, worker, CaseAccess.Read, false)).AssignmentId;
        Assert.IsNull((await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId)).Assignments.Lead);
        await host.GetDataPortal<SetAssignmentAccessCommand>().PortalExecuteAsync(caseId, id, CaseAccess.Edit);
        Assert.AreEqual(id, (await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId)).Assignments.Lead?.Id);

        // Assignment grants case access, so the data layer takes only case workers (CASE-8).
        await Assert.ThrowsExactlyAsync<DataPortalException>(
            async () => await host.GetDataPortal<AssignCaseWorkerCommand>().PortalExecuteAsync(caseId, reporter, CaseAccess.Read, false));
    }

    [TestMethod]
    public async Task TheDataLayerKeepsKeyDatesInOrderAndInThePast()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        var dal = new Mcm.CaseManager.Dal.Postgres.CaseDal(TestDatabase.SessionsFor(editor));
        var c = await dal.GetAsync(caseId);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.UpdateAsync(
            new CaseUpdateData(caseId, c!.Version, new DateOnly(2026, 6, 1), null, new DateOnly(2026, 1, 1))));
        var tomorrow = McmTime.LocalDate(DateTimeOffset.UtcNow).AddDays(1);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await dal.UpdateAsync(
            new CaseUpdateData(caseId, c!.Version, tomorrow, null, null)));
    }

    [TestMethod]
    public async Task OpeningTheIntakeFormIsLoggedAndDatesOnlyCountForAnAccept()
    {
        var intakeUser = await TestData.CreateUserAsync("intake");
        var inquiryId = await CreateInquiryAsync(intakeUser);
        await using var host = HostFor(await SignInAsync(intakeUser));
        var intake = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);

        await using (var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM audit.access_log WHERE user_id = @intakeUser AND record_type = 'inquiry' AND @inquiryId = ANY(record_ids)",
                new { intakeUser, inquiryId }));
        }

        // Dates entered while "accept" was chosen don't block a decline (the form hides them).
        intake.MissingSince = DateTime.Today.AddDays(-2);
        intake.ReportedOn = DateTime.Today.AddDays(-5);
        intake.Reason = "Located before intake.";
        Assert.IsFalse(intake.IsSavable);
        intake.Decision = IntakeDecisions.Decline;
        Assert.IsTrue(intake.IsSavable);
    }
}
