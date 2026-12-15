using System.IO.Compression;
using System.Text;
using Dapper;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Reports;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The full export (ADM-3).</summary>
[TestClass]
public sealed class FullExportTests
{
    private static FullExportDal DalFor(Guid user)
    {
        // One factory, so the document store joins the export's snapshot session.
        var sessions = TestDatabase.SessionsFor(user);
        return new FullExportDal(sessions, new PostgresDocumentStore(sessions));
    }

    [TestMethod]
    public async Task EveryTableAndFileGoesOutInOneZipForAnExportingDirector()
    {
        var director = await TestData.CreateUserAsync("director", "export");
        var worker = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker, "edit", lead: true);
        var bytes = Encoding.UTF8.GetBytes("Synthetic file for the full export " + Guid.NewGuid());
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Case, caseId);
            var token = Guid.NewGuid();
            document.AttachFile(token, "notes/../synthetic note.txt", bytes.Length);
            document.Description = "Synthetic";
            Uploads.Register(token, worker, new MemoryStream(bytes), bytes.Length);
            documentId = (await document.SaveAsync()).Id;
        }
        string number;
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            number = await conn.ExecuteScalarAsync<string>("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId }) ?? "";

        Assert.IsNull(await DalFor(director).RefusalAsync());
        using var buffer = new MemoryStream();
        FullExportManifest manifest;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            manifest = await DalFor(director).ExportAsync(path => zip.CreateEntry(path).Open());

        buffer.Position = 0;
        using var read = new ZipArchive(buffer, ZipArchiveMode.Read);
        string Text(string path)
        {
            using var reader = new StreamReader(read.GetEntry(path)!.Open());
            return reader.ReadToEnd();
        }
        StringAssert.StartsWith(Text("data/mcm.case_file.csv"), "id,");
        StringAssert.Contains(Text("data/mcm.case_file.csv"), number);
        StringAssert.Contains(Text("data/_columns.csv"), "case_file");
        Assert.IsNotNull(read.GetEntry("data/audit.access_log.csv"), "The audit logs go too.");
        foreach (var excluded in FullExportValues.Excluded)
            Assert.IsNull(read.GetEntry($"data/{excluded}.csv"), excluded + " is left out.");
        var file = read.Entries.Single(e => e.FullName.StartsWith($"files/{documentId}/", StringComparison.Ordinal));
        Assert.AreEqual($"files/{documentId}/synthetic note.txt", file.FullName, "No folders from the uploaded name.");
        using (var content = new MemoryStream())
        {
            using (var s = file.Open())
                s.CopyTo(content);
            CollectionAssert.AreEqual(bytes, content.ToArray());
        }
        Assert.IsTrue(manifest.Files >= 1);
        CollectionAssert.Contains(manifest.Tables.ToList(), "mcm.person");
    }

    [TestMethod]
    public async Task ExportingDirectorsMayExportEvenRecordsAboutThemselves()
    {
        var plain = await TestData.CreateUserAsync("director");
        StringAssert.Contains(await DalFor(plain).RefusalAsync(), "Export permission");
        var worker = await TestData.CreateUserAsync("case_worker", "export");
        StringAssert.Contains(await DalFor(worker).RefusalAsync(), "for Directors");
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await DalFor(worker).ExportAsync(_ => Stream.Null));

        // TEAM-11: a Director who takes part in a case may still export (allowed 2026-12-14); the page and the access log say it included records hidden from them.
        var involved = await TestData.CreateUserAsync("director", "export");
        var own = await TestData.CreatePersonAsync("Noor", "Own" + Guid.NewGuid().ToString("N")[..6]);
        var caseId = await TestData.CreateCaseAsync();
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @own WHERE id = @involved", new { own, involved }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseId, @own, 'reporting_party')", new { caseId, own }));
            await s.CommitAsync();
        }
        Assert.IsNull(await DalFor(involved).RefusalAsync());
        Assert.IsTrue((await DalFor(involved).CheckAsync()).IncludesHidden);

        // Their own PEP file (PEP-10) is never shown to them, an export included: refused.
        var pepDirector = await TestData.CreateUserAsync("director", "export");
        var self = await TestData.CreatePersonAsync("Remy", "Self" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @self WHERE id = @pepDirector", new { self, pepDirector }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.pep (person_id, reason, designated_by) VALUES (@self, 'Synthetic', @involved)", new { self, involved }));
            await s.CommitAsync();
        }
        var pepRefusal = await DalFor(pepDirector).RefusalAsync();
        StringAssert.Contains(pepRefusal, "can't make a full export");
        Assert.IsFalse(pepRefusal!.Contains("PEP", StringComparison.OrdinalIgnoreCase), "The refusal doesn't say why.");
        Assert.IsFalse((await DalFor(pepDirector).CheckAsync()).IncludesHidden);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await DalFor(pepDirector).ExportAsync(_ => Stream.Null));
        // A request to designate them is kept from them too, though no PEP file exists.
        var proposed = await TestData.CreateUserAsync("director", "export");
        var proposedPerson = await TestData.CreatePersonAsync("Ilse", "Proposed" + Guid.NewGuid().ToString("N")[..6]);
        var requestCase = await TestData.CreateCaseAsync();
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @proposedPerson WHERE id = @proposed", new { proposedPerson, proposed }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.pep_request (person_id, case_id, note, requested_by) VALUES (@proposedPerson, @requestCase, 'Synthetic', @involved)",
                new { proposedPerson, requestCase, involved }));
            await s.CommitAsync();
        }
        StringAssert.Contains(await DalFor(proposed).RefusalAsync(), "can't make a full export");
        // Unlinking the account first doesn't get round it.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = NULL WHERE id = @proposed", new { proposed }));
            await s.CommitAsync();
        }
        StringAssert.Contains(await DalFor(proposed).RefusalAsync(), "can't make a full export");

        // Linked to their own person record and nothing else: hidden from them elsewhere (TEAM-11), included here.
        var linked = await TestData.CreateUserAsync("director", "export");
        var linkedPerson = await TestData.CreatePersonAsync("Tam", "Linked" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @linkedPerson WHERE id = @linked", new { linkedPerson, linked }));
            await s.CommitAsync();
        }
        Assert.IsNull(await DalFor(linked).RefusalAsync());
        Assert.IsTrue((await DalFor(linked).CheckAsync()).IncludesHidden);
        // The export itself goes ahead, and tells the caller (for the access log) from its own snapshot.
        bool? startedWithHidden = null;
        var linkedManifest = await DalFor(linked).ExportAsync(_ => Stream.Null, hidden => { startedWithHidden = hidden; return Task.CompletedTask; });
        Assert.IsTrue(startedWithHidden);
        Assert.IsTrue(linkedManifest.IncludesHidden);
        Assert.IsFalse((await DalFor(worker).CheckAsync()).IncludesHidden, "Only an exporting Director's own records count.");
        Assert.IsFalse((await DalFor(await TestData.CreateUserAsync("director", "export")).CheckAsync()).IncludesHidden, "Nothing is hidden from an unlinked Director.");

        Assert.AreEqual("_CON.txt", FullExportDal.SafeName("CON.txt"));
        Assert.AreEqual("_com¹.log", FullExportDal.SafeName("com¹.log"));
        var longName = FullExportDal.SafeName(new string('a', 300) + ".pdf");
        Assert.IsTrue(longName.Length <= 150 && longName.EndsWith(".pdf", StringComparison.Ordinal));
        Assert.AreEqual("a_b.pdf", FullExportDal.SafeName("x/y\\a:b.pdf"));

        // The page's check, through the business layer.
        await using var host = HostFor(await SignInAsync(involved));
        var access = await host.GetDataPortal<FullExportAccess>().PortalFetchAsync();
        Assert.IsTrue(string.IsNullOrEmpty(access.Refusal));
        Assert.IsTrue(access.IncludesHidden);
    }
}
