using Dapper;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// People search (PER-4) and duplicate warnings (PER-5) against the real database. Every
/// test uses its own made-up names, since the tests share one database.
/// </summary>
[TestClass]
public sealed class PersonSearchTests
{
    private sealed record Hit(Guid Id, string MatchedOn, string? MatchedText);

    private sealed record Dup(Guid Id, string Reasons);

    // Results are copied out before the host is disposed: a CSLA object can't be read once
    // its service provider is gone.
    private static async Task<List<Hit>> SearchAsync(string query)
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        return [.. (await host.GetDataPortal<PersonSearchList>().PortalFetchAsync(query)).Select(r => new Hit(r.Id, r.MatchedOn, r.MatchedText))];
    }

    [TestMethod]
    [DataRow("Thaddeus Quillfeather", "exact")]
    [DataRow("thadeus quilfeather", "misspelled")]
    [DataRow("Quillfeather Thaddeus", "word order")]
    [DataRow("Quillfea", "partial")]
    [DataRow("Thad Quill", "partial words")]
    public async Task NamesMatchTolerantly(string query, string why)
    {
        var id = await TestData.CreatePersonAsync("Thaddeus", "Quillfeather");
        var results = await SearchAsync(query);
        Assert.IsTrue(results.Any(r => r.Id == id), $"{why}: '{query}' didn't find the person");
    }

    [TestMethod]
    public async Task AccentsDontMatter()
    {
        var id = await TestData.CreatePersonAsync("Zoë", "Ibáñez-Krol");
        var results = await SearchAsync("zoe ibanez-krol");
        Assert.AreEqual(id, results.First().Id);
    }

    [TestMethod]
    public async Task OtherNamesAreSearched()
    {
        var id = await TestData.CreatePersonAsync("Beatrix", "Vandermolen", aliases: ["Trixie Stormcrow"]);
        var hit = (await SearchAsync("trixie stormcrow")).Single(r => r.Id == id);
        Assert.AreEqual("other name", hit.MatchedOn);
        Assert.AreEqual("Trixie Stormcrow", hit.MatchedText);
    }

    [TestMethod]
    [DataRow("(612) 555-0187")]
    [DataRow("6125550187")]
    [DataRow("1-612-555-0187")]
    [DataRow("555-0187")]
    public async Task PhonesMatchWhateverTheFormatting(string query)
    {
        var id = await TestData.CreatePersonAsync("Odalys", "Penhallow", phones: ["612.555.0187"]);
        var hit = (await SearchAsync(query)).Single(r => r.Id == id);
        Assert.AreEqual("phone", hit.MatchedOn);
    }

    [TestMethod]
    public async Task EmailsMatchIgnoringCase()
    {
        var id = await TestData.CreatePersonAsync("Caspian", "Moreau-Lind", emails: ["C.Moreau-Lind@Example.org"]);
        Assert.IsTrue((await SearchAsync("c.moreau-lind@example")).Any(r => r.Id == id));
    }

    [TestMethod]
    public async Task ANameMatchOutranksPartOfSomeoneElsesEmail()
    {
        var named = await TestData.CreatePersonAsync("Quorra", "Belvedere");
        var other = await TestData.CreatePersonAsync("Lionel", "Ashdown", emails: ["quorra.fan.club@example.org"]);
        var hits = await SearchAsync("quorra");
        Assert.AreEqual(named, hits[0].Id);
        Assert.AreEqual("name", hits[0].MatchedOn);
        Assert.IsTrue(hits.Any(h => h.Id == other), "the email match still shows, lower down");
    }

    [TestMethod]
    public async Task UnrelatedNamesDontMatch()
    {
        var id = await TestData.CreatePersonAsync("Wilhelmina", "Fairweather");
        Assert.IsFalse((await SearchAsync("Kowalczyk")).Any(r => r.Id == id));
    }

    [TestMethod]
    public async Task SearchesAreAccessLoggedWithWhatWasSearchedFor()
    {
        var id = await TestData.CreatePersonAsync("Perpetua", "Glasswing");
        var intake = await TestData.CreateUserAsync("intake");
        await using (var host = HostFor(await SignInAsync(intake)))
            await host.GetDataPortal<PersonSearchList>().PortalFetchAsync("Glasswing");

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entry = await connection.QuerySingleAsync<(string Action, Guid[] RecordIds, string Detail)>(
            "SELECT action, record_ids, detail FROM audit.access_log WHERE user_id = @intake", new { intake });
        Assert.AreEqual(AccessAction.Search, entry.Action);
        CollectionAssert.Contains(entry.RecordIds, id);
        Assert.Contains("Glasswing", entry.Detail);
    }

    private static async Task<List<Dup>> DuplicatesAsync(
        string given, string family, DateTime? birthDate = null, int? birthYear = null, string? phone = null, string? email = null,
        string? alias = null)
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, given, family);
        person.BirthDate = birthDate;
        person.BirthYear = birthYear;
        if (phone is not null)
            await AddContactAsync(host, person, "phone", phone);
        if (email is not null)
            await AddContactAsync(host, person, "email", email);
        if (alias is not null)
            await AddAliasAsync(host, person, alias);
        return [.. (await host.GetDataPortal<PersonDuplicateList>().PortalFetchAsync(person)).Select(d => new Dup(d.Id, d.Reasons))];
    }

    [TestMethod]
    public async Task ASimilarNameWithTheSameDateOfBirthIsALikelyDuplicate()
    {
        var id = await TestData.CreatePersonAsync("Leopold", "Ashcombe", birthDate: new DateTime(2009, 6, 3));
        var hit = (await DuplicatesAsync("Leopald", "Ashcomb", birthDate: new DateTime(2009, 6, 3))).Single(d => d.Id == id);
        Assert.Contains("same date of birth", hit.Reasons);
    }

    [TestMethod]
    public async Task ASimilarNameWithTheSamePhoneIsALikelyDuplicate()
    {
        var id = await TestData.CreatePersonAsync("Marguerite", "Ellingboe", phones: ["(952) 555-0164"]);
        var hit = (await DuplicatesAsync("Margarite", "Ellingbo", phone: "952 555 0164")).Single(d => d.Id == id);
        Assert.Contains("same phone", hit.Reasons);
    }

    [TestMethod]
    public async Task AnOtherNameCanBeTheSimilarName()
    {
        var id = await TestData.CreatePersonAsync("Rosalind", "Thistlewood", aliases: ["Roz Pemberly"], emails: ["roz.p@example.org"]);
        var hit = (await DuplicatesAsync("Roz", "Pemberley", email: "ROZ.P@example.org")).Single(d => d.Id == id);
        Assert.Contains("same email", hit.Reasons);
    }

    [TestMethod]
    public async Task ASimilarNameAloneIsNotADuplicate()
    {
        var id = await TestData.CreatePersonAsync("Augustin", "Merriweather", birthDate: new DateTime(1990, 1, 1));
        var hits = await DuplicatesAsync("Augustin", "Merriweather", birthDate: new DateTime(2015, 5, 5));
        Assert.IsFalse(hits.Any(d => d.Id == id));
    }

    [TestMethod]
    public async Task TheSamePhoneWithADifferentNameIsNotADuplicate()
    {
        var id = await TestData.CreatePersonAsync("Cordelia", "Brightwater", phones: ["651-555-0133"]);
        var hits = await DuplicatesAsync("Ignatius", "Kowalczyk", phone: "651-555-0133");
        Assert.IsFalse(hits.Any(d => d.Id == id));
    }

    [TestMethod]
    public async Task AnApproximateAgeCountsAsAboutTheSameAge()
    {
        var id = await TestData.CreatePersonAsync("Evangeline", "Stroud", birthYear: 2010);
        var hit = (await DuplicatesAsync("Evangelina", "Stroud", birthDate: new DateTime(2011, 2, 2))).Single(d => d.Id == id);
        Assert.Contains("about the same age", hit.Reasons);
    }

    [TestMethod]
    public async Task APersonIsNotTheirOwnDuplicate()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var person = await NewPersonAsync(host, "Florian", "Haverstock");
        person.BirthDate = new DateTime(2008, 8, 8);
        person = await person.SaveAsync();

        var hits = await host.GetDataPortal<PersonDuplicateList>().PortalFetchAsync(person);
        Assert.IsFalse(hits.Any(d => d.Id == person.Id));
    }
}
