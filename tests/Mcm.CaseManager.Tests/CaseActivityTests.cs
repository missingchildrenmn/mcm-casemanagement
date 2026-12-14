using Csla;
using Dapper;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Activities on cases (ACT-1) and interpreters (ACT-4).</summary>
[TestClass]
public sealed class CaseActivityTests
{
    private static async Task<(Guid Type, Guid Language)> ChoicesAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var type = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "SELECT id FROM mcm.activity_type WHERE NOT retired AND consent_service_id IS NULL ORDER BY sort_order LIMIT 1", null));
        var language = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("SELECT id FROM mcm.language ORDER BY name LIMIT 1", null));
        await s.CommitAsync();
        return (type, language);
    }

    [TestMethod]
    public async Task AnActivityOnACaseRecordsWhoInterpreted()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await TestData.AssignAsync(caseId, reader, "read");
        var (type, language) = await ChoicesAsync();

        await using var host = HostFor(await SignInAsync(editor));
        // A case offers the types that need signed consent; an inquiry doesn't (CASE-28).
        var caseTypes = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.CaseActivityTypes);
        var inquiryTypes = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.ActivityTypes);
        Assert.IsTrue(caseTypes.Any(t => t.Name == "Search assistance"));
        Assert.IsFalse(inquiryTypes.Any(t => t.Name == "Search assistance"));

        var a = await host.GetDataPortal<ActivityEdit>().PortalCreateForCaseAsync(RecordRef.Case, caseId);
        a.TypeId = type;
        a.Narrative = "Synthetic call with the family.";
        a.InterpreterUsed = true;
        a.InterpreterLanguageId = language.ToString();
        a.InterpreterName = "Example Language Services";
        a = await a.SaveAsync();

        var list = await host.GetDataPortal<ActivityList>().PortalFetchForCaseAsync(RecordRef.Case, caseId);
        Assert.AreEqual(a.Id, list.Single().Id);
        var again = await host.GetDataPortal<ActivityEdit>().PortalFetchAsync(a.Id);
        Assert.IsTrue(again.InterpreterUsed);
        Assert.AreEqual(language.ToString(), again.InterpreterLanguageId);
        Assert.AreEqual("Example Language Services", again.InterpreterName);
        Assert.IsNotNull(again.InterpreterLanguageName);

        // Untick it and the details go.
        again.InterpreterUsed = false;
        again = await again.SaveAsync();
        var cleared = await host.GetDataPortal<ActivityEdit>().PortalFetchAsync(a.Id);
        Assert.IsFalse(cleared.InterpreterUsed);
        Assert.IsTrue(string.IsNullOrEmpty(cleared.InterpreterName));

        // Someone who isn't on MCM's team can't be recorded as the team interpreter.
        var outsider = await TestData.CreatePersonAsync("Sample", "Outsider" + Guid.NewGuid().ToString("N")[..6]);
        cleared.InterpreterUsed = true;
        cleared.InterpreterPersonId = outsider.ToString();
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await cleared.SaveAsync());

        // Read-only access can't add one.
        await using var readerHost = HostFor(await SignInAsync(reader));
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => readerHost.GetDataPortal<ActivityEdit>().PortalCreateForCaseAsync(RecordRef.Case, caseId));
        Assert.HasCount(1, await readerHost.GetDataPortal<ActivityList>().PortalFetchForCaseAsync(RecordRef.Case, caseId));

        // Someone not on the case gets nothing.
        var outsiderUser = await TestData.CreateUserAsync("case_worker");
        await using var outsiderHost = HostFor(await SignInAsync(outsiderUser));
        await Assert.ThrowsExactlyAsync<DataPortalException>(() => outsiderHost.GetDataPortal<ActivityList>().PortalFetchForCaseAsync(RecordRef.Case, caseId));
    }
}
