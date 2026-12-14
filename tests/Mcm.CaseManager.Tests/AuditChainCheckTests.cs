using System.Security.Claims;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace Mcm.CaseManager.Tests;

/// <summary>The audit check screen's command (AUD-3): who may run it, and that running it is logged.</summary>
[TestClass]
public sealed class AuditChainCheckTests
{
    // Create the host in the test method itself, not in an async helper: CslaTestHost keeps the
    // test principal in async-local state, which an async helper's return discards.
    private static CslaTestHost HostFor(ClaimsPrincipal principal) => CslaTestHost.Create(t => t
        .AsPrincipal(principal)
        .ConfigureServices(services =>
        {
            services.AddMcmPostgres(TestDatabase.AppConnectionString);
            services.AddScoped<IUserContext, CslaUserContext>();
        }));

    private static async Task<ClaimsPrincipal> SignInAsync(Guid userId)
        => McmPrincipalFactory.Create(await TestDatabase.DalFor(null).Users.GetAccessAsync(userId), "test-session");

    [TestMethod]
    public async Task AnAdministratorRunsTheCheckAndItIsAccessLogged()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));

        var result = await host.GetDataPortal<AuditChainCheck>().PortalExecuteAsync();

        Assert.IsTrue(result.IsIntact);
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entry = await connection.QuerySingleAsync<(string Action, string Detail)>(
            "SELECT action, detail FROM audit.access_log WHERE user_id = @admin", new { admin });
        Assert.AreEqual(AccessAction.Report, entry.Action);
        Assert.AreEqual("audit chain check", entry.Detail);
    }

    [TestMethod]
    [DataRow("case_worker")]
    [DataRow("reporter")]
    public async Task OtherRolesCantRunTheCheck(string role)
    {
        var user = await TestData.CreateUserAsync(role);
        await using var host = HostFor(await SignInAsync(user));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<AuditChainCheck>().PortalExecuteAsync());
    }
}
