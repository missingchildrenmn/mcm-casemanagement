using Csla;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Lookup lists (ADM-1), tags (CASE-17, CASE-22, CASE-24, CASE-25) and redundancy warnings (ADM-4).</summary>
[TestClass]
public sealed class ListsTests
{
    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..6]}";

    private static async Task<TagEdit> AddTagAsync(Csla.Testing.CslaTestHost host, string name, Guid parent = default, string? keywords = null)
    {
        var tag = await host.GetDataPortal<TagEdit>().PortalCreateAsync(parent);
        tag.Name = name;
        tag.Definition = $"Synthetic definition of {name}";
        tag.Keywords = keywords;
        Assert.IsTrue(tag.IsValid, tag.BrokenRulesCollection.ToString());
        return await tag.SaveAsync();
    }

    [TestMethod]
    public async Task TheAdministratorAddsRenamesAndRetiresEntries()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.CaseCategories);
        item.Name = Unique("Synthetic category");
        item.Definition = "Used only in tests.";
        item = await item.SaveAsync();

        item.Name += " (renamed)";
        item.Retired = true;
        item = await item.SaveAsync();

        var list = await host.GetDataPortal<LookupAdminList>().PortalFetchAsync(LookupLists.CaseCategories);
        var found = list.Single(x => x.Id == item.Id);
        Assert.IsTrue(found.Retired);
        Assert.EndsWith("(renamed)", found.Name);
        Assert.AreEqual("Used only in tests.", found.Definition);

        var language = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.Languages);
        language.Name = Unique("Synthetic language");
        language.Definition = "ignored";
        language = await language.SaveAsync();
        Assert.IsNull((await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.Languages, language.Id)).Definition);
    }

    [TestMethod]
    public async Task OnlyTheAdministratorChangesLists()
    {
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.ActivityTypes));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<TagEdit>().PortalCreateAsync(Guid.Empty));

        // The data layer refuses too, whatever the business layer allowed.
        var dal = new Dal.Postgres.TagDal(TestDatabase.SessionsFor(director));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.InsertAsync(
            new TagData(Guid.Empty, null, Unique("Sneaky"), null, [], 100, false, string.Empty, 0, 0, 0)));

        // Everyone who works with records can read the tags, for the picker.
        var tags = await host.GetDataPortal<TagList>().PortalFetchAsync(TagQuery.Children, string.Empty, false);
        Assert.IsNotNull(tags);
    }

    [TestMethod]
    public async Task TheStartingInquiryTypeCantBeRetired()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var types = await host.GetDataPortal<LookupAdminList>().PortalFetchAsync(LookupLists.InquiryTypes);
        var unclassified = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(
            LookupLists.InquiryTypes, types.Single(t => t.Name == "Not yet classified").Id);
        Assert.AreEqual("unclassified", unclassified.Code);
        unclassified.Retired = true;
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => unclassified.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        // Tips have their own tab and review list, so they stay too.
        var tip = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(
            LookupLists.InquiryTypes, types.Single(t => t.Name == "Tip / information report" || t.Name.StartsWith("Tip", StringComparison.Ordinal)).Id);
        tip.Retired = true;
        ex = await Assert.ThrowsAsync<DataPortalException>(() => tip.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task OnlyRecordRolesAndTheAdministratorReadTags()
    {
        var reporter = await TestData.CreateUserAsync("reporter");
        var dal = new Dal.Postgres.TagDal(TestDatabase.SessionsFor(reporter));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.SearchAsync("medical", 5));
        await using var host = HostFor(await SignInAsync(reporter));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => host.GetDataPortal<TagList>().PortalFetchAsync(TagQuery.Search, "medical", false));
    }

    [TestMethod]
    public async Task TagsGoAtMostThreeLevelsDeepAndNeverUnderThemselves()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var top = await AddTagAsync(host, Unique("Vulnerable"));
        var middle = await AddTagAsync(host, "Medical", top.Id);
        var leaf = await AddTagAsync(host, "Asthma", middle.Id, "breathing, inhaler");
        Assert.AreEqual($"{top.Name} › Medical › Asthma", leaf.Path);

        var tooDeep = await host.GetDataPortal<TagEdit>().PortalCreateAsync(leaf.Id);
        tooDeep.Name = "Fourth level";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => tooDeep.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        top.ParentId = leaf.Id;
        ex = await Assert.ThrowsAsync<DataPortalException>(() => top.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        // A two-level branch can't go under a second-level tag.
        var other = await AddTagAsync(host, Unique("Other top"));
        var otherChild = await AddTagAsync(host, "Child", other.Id);
        var fetchedTop = await host.GetDataPortal<TagEdit>().PortalFetchAsync(top.Id);
        fetchedTop.ParentId = otherChild.Id;
        ex = await Assert.ThrowsAsync<DataPortalException>(() => fetchedTop.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        var named = await host.GetDataPortal<TagEdit>().PortalCreateAsync(Guid.Empty);
        named.Name = "Medical › Other";
        Assert.IsFalse(named.IsValid);
        var dal = new Dal.Postgres.TagDal(TestDatabase.SessionsFor(admin));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.InsertAsync(
            new TagData(Guid.Empty, null, Unique("Medical › Other"), null, [], 100, false, string.Empty, 0, 0, 0)));
        Assert.AreEqual(3, (await dal.GetAsync(leaf.Id))!.Depth);

        var sibling = await host.GetDataPortal<TagEdit>().PortalCreateAsync(middle.Id);
        sibling.Name = "asthma";
        ex = await Assert.ThrowsAsync<DataPortalException>(() => sibling.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    /// <summary>CASE-24, CASE-25: search by part of a name or a keyword; retired tags aren't offered.</summary>
    [TestMethod]
    public async Task TheSearchFindsTagsByNameOrKeyword()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        var intake = await TestData.CreateUserAsync("intake");
        var word = $"zq{Guid.NewGuid().ToString("N")[..5]}";
        Guid adhdId;
        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var top = await AddTagAsync(host, Unique("Vulnerable"));
            adhdId = (await AddTagAsync(host, $"ADHD {word}", top.Id, $"ADD, attention{word}")).Id;
            var retired = await AddTagAsync(host, $"Old {word}", top.Id);
            retired.Retired = true;
            retired = await retired.SaveAsync();
        }

        await using var user = HostFor(await SignInAsync(intake));
        var byName = await user.GetDataPortal<TagList>().PortalFetchAsync(TagQuery.Search, word, false);
        Assert.AreEqual(adhdId, byName.Single().Id);
        Assert.IsNotNull(byName.Single().ParentPath);
        var byKeyword = await user.GetDataPortal<TagList>().PortalFetchAsync(TagQuery.Search, $"attention{word}", false);
        Assert.AreEqual(adhdId, byKeyword.Single().Id);

        var chips = await user.GetDataPortal<TagList>().PortalFetchAsync(TagQuery.Selected, TagText.JoinIds([adhdId]), false);
        Assert.AreEqual(adhdId, chips.Single().Id);
    }

    /// <summary>ADM-4: the warnings for a proposed tag, and the possible-duplicates list.</summary>
    [TestMethod]
    public async Task RedundantTagsAreWarnedAbout()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var word = $"Qx{Guid.NewGuid().ToString("N")[..5]}";
        var a = await AddTagAsync(host, Unique("Branch A"));
        var b = await AddTagAsync(host, Unique("Branch B"));
        var existing = await AddTagAsync(host, $"{word} Disorder", a.Id, $"{word}kw");
        var retired = await AddTagAsync(host, $"{word} Retired", a.Id);
        retired.Retired = true;
        retired = await retired.SaveAsync();

        async Task<NameWarningList> CheckAsync(string name, string keywords, Guid parent)
            => await host.GetDataPortal<NameWarningList>().PortalFetchAsync(NameWarningList.Tags, Guid.Empty, parent, name, keywords);

        var same = await CheckAsync($"{word.ToUpperInvariant()}  disorder!", string.Empty, b.Id);
        Assert.IsTrue(same.Any(w => w.Kind == "same_name" && w.Id == existing.Id));
        var hyphen = await CheckAsync($"{word}-disorder", string.Empty, b.Id);
        Assert.IsTrue(hyphen.Any(w => w.Kind == "same_name" && w.Id == existing.Id));
        var plural = await CheckAsync($"{word} Disorders", string.Empty, b.Id);
        Assert.IsTrue(plural.Any(w => w.Kind == "similar_name" && w.Id == existing.Id));
        Assert.IsFalse((await CheckAsync($"{word} Analysis", string.Empty, b.Id)).Any(w => w.Kind == "same_name"));
        var near = await CheckAsync($"{word} Disordr", string.Empty, b.Id);
        Assert.IsTrue(near.Any(w => w.Kind == "similar_name" && w.Id == existing.Id));
        var keyword = await CheckAsync($"{word}kw", string.Empty, b.Id);
        Assert.IsTrue(keyword.Any(w => w.Kind == "name_is_keyword" && w.Id == existing.Id));
        var keywordIsName = await CheckAsync(Unique("Something"), $"{word} disorder", b.Id);
        Assert.IsTrue(keywordIsName.Any(w => w.Kind == "keyword_is_name" && w.Id == existing.Id));
        var back = await CheckAsync($"{word} retired", string.Empty, b.Id);
        Assert.IsTrue(back.Any(w => w.Kind == "retired" && w.Id == retired.Id));
        var parent = await CheckAsync(a.Name, string.Empty, a.Id);
        Assert.IsTrue(parent.Any(w => w.Kind == "parent" && w.Id == a.Id));

        // Saving is still allowed, and the pair then shows in the duplicates list.
        var twin = await AddTagAsync(host, $"{word} disorder", b.Id);
        var duplicates = await host.GetDataPortal<DuplicateList>().PortalFetchAsync(NameWarningList.Tags);
        Assert.AreEqual(1, duplicates.Count(d => new[] { d.FirstId, d.SecondId }.Order().SequenceEqual(new[] { existing.Id, twin.Id }.Order())));
    }

    [TestMethod]
    public async Task SimilarLookupNamesAreWarnedAbout()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var word = $"Wv{Guid.NewGuid().ToString("N")[..5]}";
        var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.ActivityTypes);
        item.Name = $"{word} visit";
        item = await item.SaveAsync();

        var warnings = await host.GetDataPortal<NameWarningList>().PortalFetchAsync(
            LookupLists.ActivityTypes, Guid.Empty, Guid.Empty, $"{word} visits", string.Empty);
        Assert.AreEqual(item.Id, warnings.Single(w => w.Kind == "similar_name").Id);
        var own = await host.GetDataPortal<NameWarningList>().PortalFetchAsync(
            LookupLists.ActivityTypes, item.Id, Guid.Empty, item.Name, string.Empty);
        Assert.IsFalse(own.Any(w => w.Id == item.Id));
    }
}
