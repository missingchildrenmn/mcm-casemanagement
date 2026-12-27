using Csla.Blazor;
using Csla.Testing;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// The Save button follows <c>ViewModel.CanSave</c>, worked out when the record says it changed.
/// A rule that runs after that leaves the button greyed out on a record that can be saved, or
/// live on one that can't, until the next change. Everyone here is made up.
/// </summary>
[TestClass]
public sealed class SaveButtonTests
{
    private static async Task<ViewModel<T>> OpenAsync<T>(CslaTestHost host, Func<Task<T?>> open)
        where T : class
    {
        Assert.AreEqual(Csla.ApplicationContext.PropertyChangedModes.Windows, host.ApplicationContext.PropertyChangedMode, "as in the application");
        var vm = new ViewModel<T>(host.ApplicationContext);
        await vm.RefreshAsync(open);
        Assert.IsNotNull(vm.Model, vm.ViewModelErrorText);
        return vm;
    }

    [TestMethod]
    public async Task SaveFollowsThePersonsLanguages()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var vm = await OpenAsync<PersonEdit>(host, async () => await NewPersonAsync(host, "Abdi", "Example"));
        var person = vm.Model!;
        await AddLanguageAsync(host, person, "Somali", primary: true);
        await AddLanguageAsync(host, person, "English");
        Assert.IsTrue(vm.CanSave, vm.ViewModelErrorText);

        person.Languages[1].IsPrimary = true;
        Assert.IsFalse(person.IsSavable, "two primary languages");
        Assert.IsFalse(vm.CanSave, "two primary languages");

        person.Languages[1].IsPrimary = false;
        Assert.IsTrue(person.IsSavable);
        Assert.IsTrue(vm.CanSave, "one primary language again");

        await AddLanguageAsync(host, person, "Somali");
        Assert.IsFalse(vm.CanSave, "a language listed twice");

        person.Languages.RemoveAt(2);
        Assert.IsTrue(person.IsSavable);
        Assert.IsTrue(vm.CanSave, "the second listing removed");
    }

    [TestMethod]
    public async Task SaveFollowsATeamMembersSkills()
    {
        var id = await TestData.CreatePersonAsync("Aurelie", "Example" + Guid.NewGuid().ToString("N")[..8]);
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var skills = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.Skills);
        var vm = await OpenAsync<TeamDetailsEdit>(host, async () => await host.GetDataPortal<TeamDetailsEdit>().PortalFetchAsync(id));
        var team = vm.Model!;
        for (var i = 0; i < 2; i++)
        {
            var row = await host.GetChildDataPortal<PersonSkillEdit>().CreateChildAsync();
            team.Skills.Add(row);
            row.SetSkill(skills[i].Id, skills[i].Name, null);
        }
        Assert.IsTrue(vm.CanSave, vm.ViewModelErrorText);

        team.Skills[1].SetSkill(skills[0].Id, skills[0].Name, null);
        Assert.IsFalse(team.IsSavable, "a skill listed twice");
        Assert.IsFalse(vm.CanSave, "a skill listed twice");

        team.Skills[1].SetSkill(skills[1].Id, skills[1].Name, null);
        Assert.IsTrue(team.IsSavable);
        Assert.IsTrue(vm.CanSave, "two different skills again");

        team.Skills[1].SetSkill(skills[0].Id, skills[0].Name, null);
        team.Skills.RemoveAt(1);
        Assert.IsTrue(team.IsSavable);
        Assert.IsTrue(vm.CanSave, "the second listing removed");
    }

    /// <summary>TIP-6: recorded from a case, an inquiry has to be a tip.</summary>
    [TestMethod]
    public async Task SaveFollowsTheTypeOfATipRecordedFromACase()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit");
        await using var host = HostFor(await SignInAsync(worker));
        var types = await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes);
        var tip = types.First(t => t.Code == InquiryValues.TypeTip);
        var other = types.First(t => t.Code != InquiryValues.TypeTip);
        var vm = await OpenAsync<InquiryEdit>(host, async () => await host.GetDataPortal<InquiryEdit>().PortalCreateAsync());
        var inquiry = vm.Model!;
        inquiry.SetType(tip);
        inquiry.RecordForCase(caseId);
        inquiry.Description = "Synthetic: seen at a bus stop.";
        Assert.IsTrue(vm.CanSave, vm.ViewModelErrorText);

        inquiry.SetType(other);
        Assert.IsFalse(inquiry.IsSavable, "not a tip");
        Assert.IsFalse(vm.CanSave, "not a tip");

        inquiry.SetType(tip);
        Assert.IsTrue(inquiry.IsSavable);
        Assert.IsTrue(vm.CanSave, "a tip again");
    }

    /// <summary>TEAM-19: an expiry date other than the type's standard one needs a reason.</summary>
    [TestMethod]
    public async Task SaveFollowsTheTypeOfAScreening()
    {
        var id = await ScreeningTests.NewTeamMemberAsync("Wilhelmina", "Example" + Guid.NewGuid().ToString("N")[..8]);
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var vm = await OpenAsync<ScreeningRecordsEdit>(host, async () => await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(id));
        var row = await host.GetChildDataPortal<PersonScreeningEdit>().CreateChildAsync();
        vm.Model!.Screenings.Add(row);
        row.SetType(Guid.NewGuid(), "Valid for a year", 12);
        row.Status = ScreeningStatus.Cleared;
        row.CompletedOn = new DateTime(2026, 2, 1);
        row.ExpiresOn = new DateTime(2027, 2, 1);
        Assert.IsTrue(vm.CanSave, vm.ViewModelErrorText);

        row.SetType(Guid.NewGuid(), "Valid for two years", 24);
        Assert.IsFalse(vm.Model.IsSavable, "not the standard expiry, and no reason");
        Assert.IsFalse(vm.CanSave, "not the standard expiry, and no reason");

        row.SetType(Guid.NewGuid(), "Valid for a year", 12);
        Assert.IsTrue(vm.Model.IsSavable);
        Assert.IsTrue(vm.CanSave, "the standard expiry again");
    }
}
