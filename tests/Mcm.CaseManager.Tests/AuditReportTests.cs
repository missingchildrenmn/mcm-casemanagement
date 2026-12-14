using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>History (AUD-6), the audit search (AUD-4), access reports (AUD-9) and sign-in history (AUD-10).</summary>
[TestClass]
public sealed class AuditReportTests
{
    [TestMethod]
    public async Task APersonsHistoryShowsEachChangeInWords()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Odalys", "Brenneman");
        person = await person.SaveAsync();
        person.GivenName = "Odalis";
        await AddAliasAsync(host, person, "Oda");
        person = await person.SaveAsync();

        var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person.Id);
        var rename = history.Single(h => h.What == "Changed person" && h.Field == "Given name");
        Assert.AreEqual("Odalys", rename.OldValue);
        Assert.AreEqual("Odalis", rename.NewValue);
        Assert.IsTrue(history.Any(h => h.What == "Added alias" && h.NewValue == "Oda"));
        Assert.IsTrue(history.Any(h => h.What == "Added person" && h.Field == "Family name" && h.NewValue == "Brenneman"));
        Assert.IsFalse(history.Any(h => h.Field is "Created at" or "Updated by" or "Person"), "row stamps and the parent key are left out");
        Assert.IsTrue(history.All(h => h.Who.Length > 0));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @intake AND detail = 'history' AND @id = ANY(record_ids)",
            new { intake, id = person.Id }));
    }

    /// <summary>A file's History leaves out links to records the reader can't see; a person's shows its file links.</summary>
    [TestMethod]
    public async Task FileLinksShowOnlyWhereTheReaderCanSeeThem()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var intake = await TestData.CreateUserAsync("intake");
        var person = await TestData.CreatePersonAsync("Ilsabet", "Moorcroft");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Case, caseId);
            var token = Guid.NewGuid();
            document.AttachFile(token, "case-note.txt", 3);
            Uploads.Register(token, worker, new MemoryStream([1, 2, 3]), 3);
            documentId = (await document.SaveAsync()).Id;
        }
        await using (var host = HostFor(await SignInAsync(director)))
            await host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(documentId, RecordRef.Person, person, true);

        await using var intakeHost = HostFor(await SignInAsync(intake));
        var fileHistory = await intakeHost.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Document, documentId);
        var links = fileHistory.Where(h => h.What == "Added file link").Select(h => h.EntryId).Distinct().ToList();
        Assert.HasCount(1, links, "only the link to the person, not the one to the case");
        var personHistory = await intakeHost.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person);
        Assert.IsTrue(personHistory.Any(h => h.What == "Added file link" && h.Field == "File" && h.NewValue == "case-note.txt"));

        var missing = await Assert.ThrowsAsync<DataPortalException>(
            () => intakeHost.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, Guid.NewGuid()));
        Assert.IsInstanceOfType<RecordNotFoundException>(missing.BusinessException);
    }

    [TestMethod]
    public async Task HistoryFollowsTheRecordsVisibility()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        Guid taskId;
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
            task.Title = "Synthetic case task";
            taskId = (await task.SaveAsync()).Id;
            var own = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Task, taskId);
            Assert.IsTrue(own.Any(h => h.Field == "Who does it" && h.NewValue!.Length > 0 && !h.NewValue.Contains('-')),
                "the owner is shown by name, not id");
        }

        await using var other = HostFor(await SignInAsync(outsider));
        var ex = await Assert.ThrowsAsync<DataPortalException>(
            () => other.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Task, taskId));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task OnlyDirectorsSeeWhoViewedARecord()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        Guid personId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            personId = (await (await NewPersonAsync(host, "Wendeline", "Arkwright")).SaveAsync()).Id;
            await host.GetDataPortal<PersonEdit>().PortalFetchAsync(personId);
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(
                () => host.GetDataPortal<RecordViewers>().PortalFetchAsync(HistoryKinds.Person, personId));
        }
        await using var directorHost = HostFor(await SignInAsync(director));
        var viewers = await directorHost.GetDataPortal<RecordViewers>().PortalFetchAsync(HistoryKinds.Person, personId);
        Assert.IsTrue(viewers.Any(v => v.What == "Opened"));
    }

    /// <summary>AUD-4: the Administrator searches both logs but sees field names, never values.</summary>
    [TestMethod]
    public async Task TheAuditSearchShowsFieldNamesNotValues()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var admin = await TestData.CreateUserAsync("administrator");
        Guid personId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var person = await (await NewPersonAsync(host, "Quillon", "Ashgrove")).SaveAsync();
            person.FamilyName = "Ashgrove-Penn";
            personId = (await person.SaveAsync()).Id;
        }

        await using var adminHost = HostFor(await SignInAsync(admin));
        var rows = await adminHost.GetDataPortal<AuditSearch>().PortalFetchAsync(
            string.Empty, intake, personId, string.Empty, string.Empty, string.Empty);
        var update = rows.Single(r => r.Log == "change" && r.What == "Changed");
        Assert.AreEqual("person", update.Subject);
        Assert.AreEqual("Fields: Family name", update.Detail);
        Assert.IsFalse(rows.Any(r => (r.Detail ?? string.Empty).Contains("Ashgrove", StringComparison.Ordinal)));

        var views = await adminHost.GetDataPortal<AuditSearch>().PortalFetchAsync(
            "access", intake, Guid.Empty, AccessAction.View, string.Empty, string.Empty);
        Assert.IsTrue(views.All(r => r.Log == "access"));

        // An access entry's detail (here, words typed into a search) is for Directors only.
        var audit = new AuditDal(TestDatabase.SessionsFor(intake), new FixedUserContext(intake, null), TestDatabase.AppDataSource);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "person", Detail: "people search: Quillon"));
        var searches = await adminHost.GetDataPortal<AuditSearch>().PortalFetchAsync(
            "access", intake, Guid.Empty, AccessAction.Search, string.Empty, string.Empty);
        Assert.IsTrue(searches.Count > 0 && searches.All(r => r.Detail is null));
        var director = await TestData.CreateUserAsync("director");
        await using (var directorHost = HostFor(await SignInAsync(director)))
        {
            var seen = await directorHost.GetDataPortal<AuditSearch>().PortalFetchAsync(
                "access", intake, Guid.Empty, AccessAction.Search, string.Empty, string.Empty);
            Assert.IsTrue(seen.Any(r => r.Detail == "people search: Quillon"));
        }

        var intakeHost = HostFor(await SignInAsync(intake));
        await using (intakeHost)
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => intakeHost.GetDataPortal<AuditSearch>().PortalFetchAsync(
                string.Empty, Guid.Empty, Guid.Empty, string.Empty, string.Empty, string.Empty));
    }

    /// <summary>AUD-9: an inquiry's report includes its activities, tasks and files, in date order.</summary>
    [TestMethod]
    public async Task AnInquiryAccessReportCoversWhatHangsOffIt()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        Guid inquiryId, taskId;
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            inquiryId = (await (await host.GetDataPortal<InquiryEdit>().PortalCreateAsync()).SaveAsync()).Id;
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Inquiry, inquiryId);
            task.Title = "Synthetic follow-up";
            taskId = (await task.SaveAsync()).Id;
            await host.GetDataPortal<TaskEdit>().PortalFetchAsync(taskId);
        }

        await using var directorHost = HostFor(await SignInAsync(director));
        var report = await directorHost.GetDataPortal<RecordAccessReport>().PortalFetchAsync(
            HistoryKinds.Inquiry, inquiryId, Guid.Empty, string.Empty, string.Empty);
        Assert.IsTrue(report.Any(r => r.Log == "change" && r.Subject == "inquiry" && r.What == "Added"));
        Assert.IsTrue(report.Any(r => r.Log == "change" && r.Subject == "task"));
        Assert.IsTrue(report.Any(r => r.Log == "access" && r.RecordIds.Contains(taskId.ToString(), StringComparison.Ordinal)));
        CollectionAssert.AreEqual(report.Select(r => r.At).ToList(), report.Select(r => r.At).Order().ToList());

        var none = await directorHost.GetDataPortal<RecordAccessReport>().PortalFetchAsync(
            HistoryKinds.Inquiry, inquiryId, director, string.Empty, string.Empty);
        Assert.IsTrue(none.All(r => r.Who != null));
    }

    /// <summary>AUD-9: a case's report includes its own changes, its tasks and who opened it.</summary>
    [TestMethod]
    public async Task ACaseAccessReportCoversWhatHangsOffIt()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit", lead: true);
        Guid taskId;
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Case, caseId);
            task.Title = "Synthetic case follow-up";
            taskId = (await task.SaveAsync()).Id;
        }

        await using var directorHost = HostFor(await SignInAsync(director));
        var report = await directorHost.GetDataPortal<RecordAccessReport>().PortalFetchAsync(
            HistoryKinds.Case, caseId, Guid.Empty, string.Empty, string.Empty);
        Assert.IsTrue(report.Any(r => r.Log == "change" && r.Subject == "task"));
        Assert.IsTrue(report.Any(r => r.Log == "access" && r.Who != null && r.RecordIds.Contains(caseId.ToString(), StringComparison.Ordinal)));
        CollectionAssert.AreEqual(report.Select(r => r.At).ToList(), report.Select(r => r.At).Order().ToList());
        Assert.IsTrue(report.Any(r => r.RecordIds.Contains(taskId.ToString(), StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ADaylightSavingDayEndsAtTheNextLocalMidnight()
    {
        var end = AuditText.DayEnd("2026-11-01")!.Value;
        Assert.AreEqual(new DateTimeOffset(2026, 11, 2, 6, 0, 0, TimeSpan.Zero), end.ToUniversalTime());
        Assert.AreEqual(TimeSpan.FromHours(25), end - AuditText.DayStart("2026-11-01")!.Value);
    }

    /// <summary>AUD-10: sign-ins paired with how the session ended.</summary>
    [TestMethod]
    public async Task SignInHistoryPairsEachSessionWithItsEnd()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        var sessions = TestDatabase.SessionsFor(intake);
        var audit = new AuditDal(sessions, new FixedUserContext(intake, null), TestDatabase.AppDataSource);
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignIn, Detail: "development sign-in; Desktop, Firefox", UserId: intake, SessionId: first));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignOut, UserId: intake, SessionId: first));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignIn, Detail: "development sign-in; Phone, Safari", UserId: intake, SessionId: second));

        await using var host = HostFor(await SignInAsync(director));
        var history = await host.GetDataPortal<SignInHistory>().PortalFetchAsync(intake, string.Empty, string.Empty);
        Assert.HasCount(2, history);
        Assert.IsNull(history[0].HowEnded, "the newest session is still open");
        Assert.AreEqual("Signed out", history[1].HowEnded);
        Assert.IsNotNull(history[1].Duration);

        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var tomorrow = McmTime.LocalDate(DateTimeOffset.UtcNow.AddDays(1)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.HasCount(2, await host.GetDataPortal<SignInHistory>().PortalFetchAsync(intake, today, today));
        Assert.IsEmpty(await host.GetDataPortal<SignInHistory>().PortalFetchAsync(intake, tomorrow, tomorrow));
    }
}
