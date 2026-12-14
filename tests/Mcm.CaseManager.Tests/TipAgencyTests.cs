using Csla;
using Dapper;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Passing a tip to an agency (TIP-3, TIP-11) and its count as a professional contact (PRO-2).</summary>
[TestClass]
public sealed class TipAgencyTests
{
    private static async Task<Guid> CreateTipAsync(Guid recordedBy, bool protectedSource)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var tip = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            WITH t AS (SELECT id FROM mcm.inquiry_type WHERE code = 'tip')
            INSERT INTO mcm.inquiry (number, received_at, type_id, first_type_id, recorded_by, caller_name)
            SELECT @number, now(), t.id, t.id, @recordedBy, 'Sample Caller' FROM t
            RETURNING id
            """, new { number = "T-A-" + Guid.NewGuid().ToString("N")[..12], recordedBy }));
        if (protectedSource)
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.inquiry_tip (inquiry_id, source_protected) VALUES (@tip, true)", new { tip }));
        await s.CommitAsync();
        return tip;
    }

    [TestMethod]
    public async Task TheIntakeTeamRecordsWhoATipWasPassedTo()
    {
        var (agency, officer) = await ReferralTests.AddOrganizationAsync();
        var intake = await TestData.CreateUserAsync("intake");
        var tip = await CreateTipAsync(intake, protectedSource: true);

        await using var host = HostFor(await SignInAsync(intake));
        var a = await host.GetDataPortal<ActivityEdit>().PortalCreateForInquiryAsync(tip);
        Assert.IsTrue(a.SourceProtected, "the form reminds them not to name the source");
        Assert.IsNotNull(a.AgencyTypeId);
        Assert.IsTrue(a.Agencies.Any(g => g.Id == agency));
        a.TypeId = a.AgencyTypeId.Value;
        Assert.IsTrue(a.IsAgency);
        Assert.IsFalse(a.IsValid, "the agency is needed");
        a.AgencyOrganizationId = agency.ToString();
        var people = await host.GetDataPortal<AgencyContactList>().PortalFetchAsync(agency, Guid.Empty);
        Assert.AreEqual(officer, people.Single().Id);
        a.AgencyPersonId = officer.ToString();
        a.AgencyMethod = "online_form";
        a.AgencyReference = "SYN-2041";
        a.Narrative = "Passed to the agency's tip line.";
        Assert.IsTrue(a.IsValid);
        a = await a.SaveAsync();

        var again = await host.GetDataPortal<ActivityEdit>().PortalFetchAsync(a.Id);
        Assert.AreEqual(agency.ToString(), again.AgencyOrganizationId);
        Assert.AreEqual(officer.ToString(), again.AgencyPersonId);
        Assert.AreEqual("online_form", again.AgencyMethod);
        Assert.AreEqual("SYN-2041", again.AgencyReference);
        Assert.IsNotNull(again.AgencyOrganizationName);

        // TIP-11: the tip's activities say where it went.
        var list = await host.GetDataPortal<ActivityList>().PortalFetchAsync(tip, false);
        StringAssert.StartsWith(list.Single().TypeName, "Passed to agency: ");

        // PRO-2: it counts as a contact with the officer.
        var professional = await host.GetDataPortal<PersonProfessional>().PortalFetchAsync(officer);
        Assert.AreEqual(1, professional.ContactActivities);

        // Changed to another kind of activity, it no longer names an agency.
        again.TypeId = (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes)).First(t => t.Code is null).Id;
        again = await again.SaveAsync();
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsNull(await connection.ExecuteScalarAsync<Guid?>(
            "SELECT agency_organization_id FROM mcm.activity WHERE id = @id", new { id = again.Id }));
    }

    [TestMethod]
    public async Task ThePersonSpokenToIsConnectedToTheAgency()
    {
        var (agency, _) = await ReferralTests.AddOrganizationAsync();
        var stranger = await TestData.CreatePersonAsync("Sample", "Stranger" + Guid.NewGuid().ToString("N")[..6]);
        var intake = await TestData.CreateUserAsync("intake");
        var tip = await CreateTipAsync(intake, protectedSource: false);

        await using var host = HostFor(await SignInAsync(intake));
        var a = await host.GetDataPortal<ActivityEdit>().PortalCreateForInquiryAsync(tip);
        Assert.IsFalse(a.SourceProtected);

        // Switching away from "passed to agency" clears what was entered for it, so it can't block the save.
        a.TypeId = a.AgencyTypeId!.Value;
        a.AgencyReference = new string('x', 300);
        Assert.IsFalse(a.IsValid);
        a.TypeId = (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes)).First(t => t.Code is null).Id;
        Assert.IsTrue(string.IsNullOrEmpty(a.AgencyReference));
        Assert.IsTrue(a.IsValid);

        a.TypeId = a.AgencyTypeId!.Value;
        a.AgencyOrganizationId = agency.ToString();
        a.AgencyPersonId = stranger.ToString();
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(() => a.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        // The database refuses a "passed to agency" activity with no agency, whatever the caller.
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var dbEx = await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(() => s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.activity (inquiry_id, type_id, occurred_at)
            SELECT @tip, id, now() FROM mcm.activity_type WHERE code = 'passed_to_agency'
            """, new { tip })));
        Assert.AreEqual("23514", dbEx.SqlState);
    }
}
