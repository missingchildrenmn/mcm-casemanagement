using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Referrals;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Referrals (REF-1), their follow-up tasks (REF-2) and a professional's contact count (PRO-2, PRO-4).</summary>
[TestClass]
public sealed class ReferralTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    /// <summary>An organization, and a professional connected to it.</summary>
    internal static async Task<(Guid Organization, Guid Professional)> AddOrganizationAsync()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var adminHost = HostFor(await SignInAsync(admin));
        var o = await adminHost.GetDataPortal<OrganizationEdit>().PortalCreateAsync();
        o.Name = Unique("Example Family Services ");
        o.Kind = "other";
        o = await o.SaveAsync();

        var professional = await TestData.CreatePersonAsync("Sample", Unique("Counselor"));
        var worker = await TestData.CreateUserAsync("case_worker");
        await using var host = HostFor(await SignInAsync(worker));
        var c = await host.GetDataPortal<PersonOrganizationEdit>().PortalCreateAsync(professional);
        c.OrganizationId = o.Id.ToString();
        c.Title = "Family counselor";
        _ = await c.SaveAsync();
        return (o.Id, professional);
    }

    [TestMethod]
    public async Task AReferralOnACaseKeepsItsStatusHistoryAndIsSeenWithTheCase()
    {
        var (organization, professional) = await AddOrganizationAsync();
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");

        await using var host = HostFor(await SignInAsync(editor));
        var r = await host.GetDataPortal<ReferralEdit>().PortalCreateAsync(RecordRef.Case, caseId);
        Assert.IsFalse(r.IsValid, "An organization is needed.");
        Assert.AreEqual(ReferralStatuses.Sent, r.Status);
        r.OrganizationId = organization.ToString();
        var contacts = await host.GetDataPortal<ReferralContactList>().PortalFetchAsync(organization, Guid.Empty);
        Assert.AreEqual(professional, contacts.Single().Id);
        r.ContactPersonId = professional.ToString();
        r.Reason = "Synthetic: counseling for the family.";
        r.ReferredOn = DateTime.Today.AddDays(3);
        Assert.IsFalse(r.IsValid, "A referral can't be dated in the future.");
        r.ReferredOn = DateTime.Today.AddDays(-1);
        r = await r.SaveAsync();

        var again = await host.GetDataPortal<ReferralEdit>().PortalFetchAsync(r.Id);
        Assert.IsTrue(again.CanEdit);
        Assert.IsNotNull(again.ContactName);
        Assert.AreEqual(ReferralStatuses.Sent, again.History.Single().ToStatus);
        again.Status = ReferralStatuses.Accepted;
        Assert.IsTrue(again.StatusChanged);
        again.StatusNote = "They called back.";
        again = await again.SaveAsync();
        // A save without a status change adds no history.
        again.Outcome = "Synthetic: first meeting booked.";
        _ = await again.SaveAsync();

        var saved = await host.GetDataPortal<ReferralEdit>().PortalFetchAsync(r.Id);
        Assert.HasCount(2, saved.History);
        Assert.AreEqual(ReferralStatuses.Sent, saved.History[1].FromStatus);
        Assert.AreEqual(ReferralStatuses.Accepted, saved.History[1].ToStatus);
        Assert.AreEqual("They called back.", saved.History[1].Note);
        Assert.AreEqual("Synthetic: first meeting booked.", saved.Outcome);

        var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Referral, r.Id);
        Assert.IsTrue(history.Any(h => h.Field == "Outcome"));

        // Read access sees it, but can't change it or add one.
        await using var readerHost = HostFor(await SignInAsync(reader));
        Assert.HasCount(1, await readerHost.GetDataPortal<ReferralList>().PortalFetchAsync(RecordRef.Case, caseId));
        var read = await readerHost.GetDataPortal<ReferralEdit>().PortalFetchAsync(r.Id);
        Assert.IsFalse(read.CanEdit);
        read.Outcome = "Changed without edit access.";
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await read.SaveAsync());
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => readerHost.GetDataPortal<ReferralEdit>().PortalCreateAsync(RecordRef.Case, caseId));

        // Someone not on the case sees nothing, and the attempt is logged.
        await using var outsiderHost = HostFor(await SignInAsync(outsider));
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => outsiderHost.GetDataPortal<ReferralList>().PortalFetchAsync(RecordRef.Case, caseId));
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => outsiderHost.GetDataPortal<ReferralEdit>().PortalFetchAsync(r.Id));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @editor AND action = 'view' AND record_type = 'referral' AND @id = ANY(record_ids))",
            new { editor, id = r.Id }));
        Assert.AreEqual(2, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @outsider AND action = 'access-denied'",
            new { outsider }));

        // The case's access report covers its referrals and their status changes (AUD-9).
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var report = await directorHost.GetDataPortal<RecordAccessReport>().PortalFetchAsync(
            HistoryKinds.Case, caseId, Guid.Empty, string.Empty, string.Empty);
        Assert.IsTrue(report.Any(x => x.Log == "change" && x.Subject == "referral"));
        Assert.AreEqual(2, report.Count(x => x.Log == "change" && x.Subject == "referral status"));
    }

    [TestMethod]
    public async Task TheContactMustWorkAtTheOrganization()
    {
        var (organization, _) = await AddOrganizationAsync();
        var (_, elsewhere) = await AddOrganizationAsync();
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(editor));
        var r = await host.GetDataPortal<ReferralEdit>().PortalCreateAsync(RecordRef.Case, caseId);
        r.OrganizationId = organization.ToString();
        r.ContactPersonId = elsewhere.ToString();
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await r.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task AFollowUpTaskHangsOnTheReferralAndItsCase()
    {
        var (organization, _) = await AddOrganizationAsync();
        var editor = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        var otherCase = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(otherCase, editor, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(editor));
        var r = await host.GetDataPortal<ReferralEdit>().PortalCreateAsync(RecordRef.Case, caseId);
        r.OrganizationId = organization.ToString();
        r = await r.SaveAsync();

        var task = await host.GetDataPortal<TaskEdit>().PortalCreateForRecordAsync(RecordRef.Referral, r.Id);
        Assert.AreEqual(RecordRef.Case, task.RecordKind);
        Assert.AreEqual(caseId, task.RecordId);
        Assert.AreEqual(r.Id, task.ReferralId);
        task.Title = "Check whether the first meeting happened";
        task = await task.SaveAsync();

        var fetched = await host.GetDataPortal<TaskEdit>().PortalFetchAsync(task.Id);
        Assert.AreEqual(r.Id, fetched.ReferralId);
        StringAssert.Contains(fetched.ReferralLabel, "Referral to");
        Assert.AreEqual(task.Id, (await host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.ForRecord, RecordRef.Referral, r.Id)).Single().Id);
        Assert.AreEqual(task.Id, (await host.GetDataPortal<TaskList>().PortalFetchAsync(TaskListKind.ForRecord, RecordRef.Case, caseId)).Single().Id);

        // The task's record and its referral's must agree, even when the data layer is called directly.
        var mismatched = new TaskData(Guid.Empty, "Wrong case", null, editor, null, null, "normal", "open",
            new RecordRef(RecordRef.Case, otherCase), null, null, null, null, null, 0, ReferralId: r.Id);
        await Assert.ThrowsExactlyAsync<RecordNotFoundException>(() => new Dal.Postgres.TaskDal(TestDatabase.SessionsFor(editor)).InsertAsync(mismatched));
    }

    [TestMethod]
    public async Task AProfessionalsContactsAreCountedFromWhatTheUserCanSee()
    {
        var (organization, professional) = await AddOrganizationAsync();
        var editor = await TestData.CreateUserAsync("case_worker");
        var other = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);

        await using var host = HostFor(await SignInAsync(editor));
        var r = await host.GetDataPortal<ReferralEdit>().PortalCreateAsync(RecordRef.Case, caseId);
        r.OrganizationId = organization.ToString();
        r.ContactPersonId = professional.ToString();
        r.ReferredOn = DateTime.Today.AddDays(-2);
        _ = await r.SaveAsync();

        var seen = await host.GetDataPortal<PersonProfessional>().PortalFetchAsync(professional);
        Assert.AreEqual(1, seen.ContactReferrals);
        Assert.AreEqual(1, seen.ContactTotal);
        Assert.AreEqual((DateTime?)DateTime.Today.AddDays(-2), seen.FirstContact);

        // A case worker not on the case doesn't learn of it from the count (PRO-4).
        await using var otherHost = HostFor(await SignInAsync(other));
        var unseen = await otherHost.GetDataPortal<PersonProfessional>().PortalFetchAsync(professional);
        Assert.AreEqual(0, unseen.ContactTotal);
        Assert.IsNull(unseen.FirstContact);
    }
}
