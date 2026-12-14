using System.Security.Claims;
using Csla;
using Csla.Configuration;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Case-level access (CASE-8, SEC-2) through the business layer and the real database: a user
/// sees only cases they're assigned to, a Director sees all, and the database's roles win over
/// whatever the principal claims.
/// </summary>
[TestClass]
public sealed class CaseAccessTests
{
    private static CslaTestHost HostFor(ClaimsPrincipal principal) => CslaTestHost.Create(t => t
        .AsPrincipal(principal)
        .ConfigureServices(services =>
        {
            services.AddMcmPostgres(TestDatabase.AppConnectionString);
            services.AddScoped<IUserContext, CslaUserContext>();
        }));

    private static async Task<ClaimsPrincipal> SignInAsync(Guid userId)
    {
        var user = await TestDatabase.DalFor(null).Users.GetAccessAsync(userId);
        return McmPrincipalFactory.Create(user, "test-session");
    }

    private static async Task<List<Guid>> VisibleCasesAsync(ClaimsPrincipal principal)
    {
        await using var host = HostFor(principal);
        var list = await host.GetDataPortal<CaseSummaryList>().PortalFetchAsync();
        return [.. list.Select(c => c.Id)];
    }

    [TestMethod]
    public async Task ACaseWorkerSeesOnlyTheirCurrentAssignments()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var assigned = await TestData.CreateCaseAsync();
        var ended = await TestData.CreateCaseAsync();
        var other = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(assigned, worker, lead: true);
        await TestData.AssignAsync(ended, worker, ended: true);

        var visible = await VisibleCasesAsync(await SignInAsync(worker));

        CollectionAssert.AreEqual(new[] { assigned }, visible);
        CollectionAssert.DoesNotContain(visible, other);
    }

    [TestMethod]
    public async Task ADirectorSeesEveryCase()
    {
        var director = await TestData.CreateUserAsync("director");
        var a = await TestData.CreateCaseAsync();
        var b = await TestData.CreateCaseAsync("closed");

        var visible = await VisibleCasesAsync(await SignInAsync(director));

        CollectionAssert.IsSubsetOf(new[] { a, b }, visible);
    }

    [TestMethod]
    public async Task AReadOnlyAssignmentCantEdit()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, access: "read");

        await using var host = HostFor(await SignInAsync(worker));
        var list = await host.GetDataPortal<CaseSummaryList>().PortalFetchAsync();

        Assert.HasCount(1, list);
        Assert.IsFalse(list[0].CanEdit);
    }

    [TestMethod]
    public async Task ADisabledUserSeesNothingEvenWithAnOldPrincipal()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        var principal = await SignInAsync(worker);

        await TestData.DisableAsync(worker);

        Assert.IsEmpty(await VisibleCasesAsync(principal));
    }

    /// <summary>ADM-8: the database decides, not the claims a principal carries.</summary>
    [TestMethod]
    public async Task ClaimingDirectorInThePrincipalDoesntWidenAccess()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var assigned = await TestData.CreateCaseAsync();
        await TestData.CreateCaseAsync();
        await TestData.AssignAsync(assigned, worker);

        var forged = McmPrincipalFactory.Create(
            new UserAccessData(worker, "forged", true, ["director"]), "forged-session");

        CollectionAssert.AreEqual(new[] { assigned }, await VisibleCasesAsync(forged));
    }

    [TestMethod]
    [DataRow("administrator")]
    [DataRow("reporter")]
    public async Task RolesWithoutRecordAccessCantFetchCases(string role)
    {
        var user = await TestData.CreateUserAsync(role);
        await using var host = HostFor(await SignInAsync(user));
        // Refused before the data portal runs the fetch, so nothing is read from the database.
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<CaseSummaryList>().PortalFetchAsync());
    }

    [TestMethod]
    public async Task ListingCasesIsAccessLogged()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);

        await VisibleCasesAsync(await SignInAsync(worker));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entry = await connection.QuerySingleAsync<(string Action, Guid[] RecordIds, string SessionId)>(
            "SELECT action, record_ids, session_id FROM audit.access_log WHERE user_id = @worker", new { worker });
        Assert.AreEqual(AccessAction.Search, entry.Action);
        CollectionAssert.AreEqual(new[] { caseId }, entry.RecordIds);
        Assert.AreEqual("test-session", entry.SessionId);
    }
}
