using System.Security.Claims;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Security;

namespace Mcm.CaseManager.Tests;

[TestClass]
public sealed class PrincipalTests
{
    [TestMethod]
    public void ACaseWorkerHasIntakeAbilitiesAndADirectorHasBoth()
    {
        CollectionAssert.AreEquivalent(new[] { "case_worker", "intake" }, McmRoles.Expand(["case_worker"]).ToArray());
        CollectionAssert.AreEquivalent(new[] { "director", "case_worker", "intake" }, McmRoles.Expand(["director"]).ToArray());
        CollectionAssert.AreEquivalent(new[] { "administrator" }, McmRoles.Expand(["administrator"]).ToArray());
    }

    [TestMethod]
    public void RolesAndPermissionsBecomeClaims()
    {
        var id = Guid.NewGuid();
        var principal = McmPrincipalFactory.Create(new UserAccessData(id, "Test", true, ["case_worker", "download"]), "s");

        Assert.IsTrue(principal.Identity!.IsAuthenticated);
        Assert.IsTrue(principal.IsInRole("intake"));
        Assert.IsFalse(principal.IsInRole("download"));
        Assert.IsTrue(McmPermissions.Has(principal, McmPermissions.Download));
        Assert.IsFalse(McmPermissions.Has(principal, McmPermissions.Export));
        Assert.AreEqual(id, McmPrincipalFactory.GetUserId(principal));
        Assert.AreEqual("s", McmPrincipalFactory.GetSessionId(principal));
    }

    [TestMethod]
    public void DisabledOrUnknownUsersAreNotAuthenticated()
    {
        Assert.IsFalse(McmPrincipalFactory.Create(null, "s").Identity!.IsAuthenticated);
        Assert.IsFalse(McmPrincipalFactory.Create(new UserAccessData(Guid.NewGuid(), "x", false, ["director"]), "s").Identity!.IsAuthenticated);
        Assert.IsNull(McmPrincipalFactory.GetUserId(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [TestMethod]
    [DataRow("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1", "phone, Safari")]
    [DataRow("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36 Edg/140.0", "computer, Edge")]
    [DataRow("Mozilla/5.0 (Linux; Android 15; Tablet) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36", "tablet, Chrome")]
    [DataRow(null, "computer, other browser")]
    public void SignInRecordsOnlyACoarseDeviceDescription(string? userAgent, string expected)
        => Assert.AreEqual(expected, DeviceDescription.From(userAgent));
}
