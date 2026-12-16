using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Components;
using Mcm.CaseManager.Components.Pages.Admin;
using Mcm.CaseManager.Components.Pages.Reports;

namespace Mcm.CaseManager.Tests;

[TestClass]
public sealed class PageRolesTests
{
    [TestMethod]
    public void TagAdminIsAnAdministratorOnlyPage()
    {
        var roles = PageRoles.Of(typeof(TagsAdmin));
        CollectionAssert.AreEqual(new[] { McmRoles.Administrator }, roles.ToArray());
        Assert.IsTrue(PageRoles.IsAdminPage(roles));
        Assert.AreEqual("Administrators", PageRoles.Describe(roles));
    }

    [TestMethod]
    public void SharedPageNamesEveryRole()
    {
        var roles = PageRoles.Of(typeof(AuditSearchPage));
        Assert.IsFalse(PageRoles.IsAdminPage(roles), "Shared with Directors, so not an Administrator page.");
        Assert.AreEqual("Directors and Administrators", PageRoles.Describe(roles));
    }

    [TestMethod]
    public void ListsReadNaturally()
    {
        Assert.AreEqual("Directors, the intake team and case workers",
            PageRoles.Describe([McmRoles.Director, McmRoles.Intake, McmRoles.CaseWorker]));
        Assert.AreEqual(string.Empty, PageRoles.Describe([]));
    }

    [TestMethod]
    public void PageWithoutRolesIsNotAnAdminPage()
    {
        Assert.AreEqual(0, PageRoles.Of(null).Count);
        Assert.IsFalse(PageRoles.IsAdminPage(PageRoles.Of(typeof(object))));
    }
}
