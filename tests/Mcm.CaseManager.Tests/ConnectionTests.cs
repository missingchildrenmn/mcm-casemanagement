using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Vehicles on a person (LINK-1) and related cases (LINK-4, LINK-5).</summary>
[TestClass]
public sealed class ConnectionTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<string> NumberOfAsync(Guid caseId)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        return await conn.ExecuteScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId }) ?? string.Empty;
    }

    [TestMethod]
    public async Task VehiclesAreRecordedChangedAndRemovedOnAPerson()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var person = await TestData.CreatePersonAsync("Sample", Unique("Driver"));
        await using var host = HostFor(await SignInAsync(worker));

        var v = await host.GetDataPortal<VehicleEdit>().PortalCreateAsync(person);
        Assert.IsFalse(v.IsValid, "A vehicle needs its make, model or plate.");
        v.Color = "Blue";
        Assert.IsFalse(v.IsValid);
        v.Plate = "syn-123 ";
        v.PlateState = "Minnesota";
        Assert.IsTrue(v.IsSavable);
        v = await v.SaveAsync();

        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            Assert.AreEqual("SYN123", await conn.ExecuteScalarAsync<string>(
                "SELECT plate_match FROM mcm.person_vehicle WHERE id = @id", new { id = v.Id }), "The plate is kept for matching (LINK-2).");

        v = await host.GetDataPortal<VehicleEdit>().PortalFetchAsync(v.Id);
        Assert.AreEqual("syn-123", v.Plate);
        v.Make = "Examplemotors";
        v = await v.SaveAsync();

        var list = await host.GetDataPortal<PersonVehicles>().PortalFetchAsync(person);
        Assert.IsTrue(list.CanEdit);
        Assert.AreEqual("Blue Examplemotors", list.Vehicles.Single().Description);

        // A stale copy can't remove a vehicle someone else changed.
        var stale = await host.GetDataPortal<VehicleEdit>().PortalFetchAsync(v.Id);
        v = await host.GetDataPortal<VehicleEdit>().PortalFetchAsync(v.Id);
        v.Model = "Synthetic";
        v = await v.SaveAsync();
        stale.Delete();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await stale.SaveAsync());

        v = await host.GetDataPortal<VehicleEdit>().PortalFetchAsync(v.Id);
        v.Delete();
        v = await v.SaveAsync();

        var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person);
        Assert.IsTrue(history.Any(h => h.What == "Added vehicle"), "The person's history shows the vehicle.");
        Assert.IsTrue(history.Any(h => h.What == "Removed vehicle"));
        list = await host.GetDataPortal<PersonVehicles>().PortalFetchAsync(person);
        Assert.HasCount(0, list.Vehicles);

        // The data layer refuses a vehicle described by nothing.
        var dal = new Mcm.CaseManager.Dal.Postgres.VehicleDal(TestDatabase.SessionsFor(worker));
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () =>
            await dal.AddAsync(new VehicleUpdate(Guid.Empty, person, null, " ", "Red", null, null, null, 0)));
        // Nor can a Reporter open vehicles at all.
        var reporter = await TestData.CreateUserAsync("reporter");
        await using var other = HostFor(await SignInAsync(reporter));
        await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
            await other.GetDataPortal<PersonVehicles>().PortalFetchAsync(person));
    }

    [TestMethod]
    public async Task ADirectorLinksRelatedCasesAndEachTeamSeesOnlyNumberAndLead()
    {
        var director = await TestData.CreateUserAsync("director");
        var leadA = await TestData.CreateUserAsync("case_worker");
        var leadB = await TestData.CreateUserAsync("case_worker");
        var caseA = await TestData.CreateCaseAsync();
        var caseB = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseA, leadA, "edit", lead: true);
        await TestData.AssignAsync(caseB, leadB, "edit", lead: true);
        var numberB = await NumberOfAsync(caseB);

        // Only a Director links.
        await using (var host = HostFor(await SignInAsync(leadA)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<RelatedCaseCommand>().PortalExecuteAsync(caseA, numberB, "Synthetic reason"));

        Guid linkId;
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var portal = host.GetDataPortal<RelatedCaseCommand>();
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await portal.PortalExecuteAsync(caseA, await NumberOfAsync(caseA), "Itself"));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await portal.PortalExecuteAsync(caseA, "no-such-number", "Synthetic reason"));
            // The number is found however it is typed (spaces, hyphens).
            _ = await portal.PortalExecuteAsync(caseA, " " + numberB.Replace("-", "", StringComparison.Ordinal) + " ", "Same synthetic vehicle seen in both cases");
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await portal.PortalExecuteAsync(caseB, await NumberOfAsync(caseA), "Again"));

            var seen = await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseA);
            Assert.IsTrue(seen.CanLink);
            var link = seen.Links.Single();
            Assert.AreEqual("Same synthetic vehicle seen in both cases", link.Reason, "Directors see the reason.");
            linkId = link.LinkId;
        }

        // Case A's lead sees case B's number and lead, can't open it and doesn't see the reason (LINK-5).
        await using (var host = HostFor(await SignInAsync(leadA)))
        {
            var seen = await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseA);
            Assert.IsFalse(seen.CanLink);
            var link = seen.Links.Single();
            Assert.AreEqual(numberB, link.OtherNumber);
            Assert.IsFalse(link.CanSee);
            Assert.IsTrue(string.IsNullOrEmpty(link.Reason));
            Assert.IsFalse(string.IsNullOrEmpty(link.OtherLead));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseB));

            var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
            Assert.IsTrue(alerts.Any(a => a.Kind == AlertKinds.RelatedCase && a.RecordId == caseA), "Each team hears of it (LINK-4).");

            // The case's history shows the link, without its reason.
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Case, caseA);
            Assert.IsTrue(history.Any(h => h.What == "Added related case link"));
            Assert.IsFalse(history.Any(h => h.NewValue?.Contains("synthetic vehicle", StringComparison.Ordinal) == true));
        }
        await using (var host = HostFor(await SignInAsync(leadB)))
        {
            var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
            Assert.IsTrue(alerts.Any(a => a.Kind == AlertKinds.RelatedCase && a.RecordId == caseB));
        }

        // Showing the other case's number is logged like a case lookup.
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            Assert.IsGreaterThan(0L, await conn.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM audit.access_log WHERE user_id = @leadA AND action = 'case-lookup' AND @caseB = ANY(record_ids)",
                new { leadA, caseB }));

        // Unlinking keeps the row; the pair can be linked again.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var portal = host.GetDataPortal<RelatedCaseCommand>();
            _ = await portal.PortalExecuteAsync(caseB, linkId, "Synthetic: not related after all");
            Assert.HasCount(0, (await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseA)).Links);
            _ = await portal.PortalExecuteAsync(caseB, await NumberOfAsync(caseA), "Synthetic: related again");
            Assert.HasCount(1, (await host.GetDataPortal<RelatedCases>().PortalFetchAsync(caseB)).Links);

            // The case access report covers the links (AUD-9).
            var report = await host.GetDataPortal<RecordAccessReport>().PortalFetchAsync(HistoryKinds.Case, caseA, Guid.Empty, string.Empty, string.Empty);
            Assert.IsTrue(report.Any(r => r.Log == "change" && r.RecordIds.Contains(linkId.ToString(), StringComparison.Ordinal)));
        }
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            Assert.AreEqual(2L, await conn.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM mcm.related_case WHERE (case_a = @caseA AND case_b = @caseB) OR (case_a = @caseB AND case_b = @caseA)",
                new { caseA, caseB }));
            await Assert.ThrowsExactlyAsync<Npgsql.PostgresException>(async () =>
                await conn.ExecuteAsync("DELETE FROM mcm.related_case WHERE id = @linkId", new { linkId }));
        }
    }
}
