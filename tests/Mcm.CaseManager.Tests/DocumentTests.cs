using System.Security.Cryptography;
using System.Text;
using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Documents (DOC-1 to DOC-4, DOC-9) through the business layer and the real database.</summary>
[TestClass]
public sealed class DocumentTests
{
    private static async Task<Guid> NewInquiryAsync(CslaTestHost host)
        => (await (await host.GetDataPortal<InquiryEdit>().PortalCreateAsync()).SaveAsync()).Id;

    /// <summary>Uploads <paramref name="bytes"/> as <paramref name="fileName"/> to a record, through DocumentEdit.</summary>
    private static async Task<DocumentEdit> UploadAsync(CslaTestHost host, Guid userId, string kind, Guid recordId, string fileName, byte[] bytes)
    {
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(kind, recordId);
        var token = Guid.NewGuid();
        document.AttachFile(token, fileName, bytes.Length);
        document.Description = "Synthetic test file";
        Uploads.Register(token, userId, new MemoryStream(bytes), bytes.Length);
        return await document.SaveAsync();
    }

    [TestMethod]
    public async Task AFileIsStoredExactlyWithItsHash()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiryId = await NewInquiryAsync(host);
        var bytes = RandomNumberGenerator.GetBytes(2_500_000); // three chunks
        bytes[0] = 0; // never by chance the start of a program (DOC-5)

        var saved = await UploadAsync(host, intake, RecordRef.Inquiry, inquiryId, "C:\\photos\\scan 1.PNG", bytes);
        Assert.AreEqual("scan 1.PNG", saved.FileName);
        Assert.AreEqual("image/png", saved.ContentType);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), saved.Sha256);
        Assert.AreEqual(bytes.Length, saved.SizeBytes);
        Assert.AreEqual(inquiryId, saved.Links.Single().RecordId);

        var dal = new DocumentDal(TestDatabase.SessionsFor(intake), new PostgresDocumentStore(TestDatabase.SessionsFor(intake)), new NoMalwareScanner());
        using var copy = new MemoryStream();
        Assert.IsTrue(await dal.CopyContentToAsync(saved.Id, copy));
        CollectionAssert.AreEqual(bytes, copy.ToArray());

        var list = await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Inquiry, inquiryId);
        Assert.AreEqual(saved.Id, list.Single().Id);
    }

    [TestMethod]
    public async Task TheBytesAreNotInTheChangeLogAndCantBeChanged()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var saved = await UploadAsync(host, intake, RecordRef.Inquiry, await NewInquiryAsync(host), "note.txt", Encoding.UTF8.GetBytes("synthetic"));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var logged = await connection.ExecuteScalarAsync<string>(
            """
            SELECT l.new_values ->> 'data' FROM audit.change_log l
              JOIN mcm.document_chunk c ON c.id = l.record_id
             WHERE l.table_name = 'mcm.document_chunk' AND c.document_id = @id
            """, new { id = saved.Id });
        Assert.AreEqual("(changed, not logged)", logged);
        var update = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => connection.ExecuteAsync(
            "UPDATE mcm.document_chunk SET data = '\\x00' WHERE document_id = @id", new { id = saved.Id }));
        Assert.AreEqual("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => connection.ExecuteAsync(
            "DELETE FROM mcm.document_chunk WHERE document_id = @id", new { id = saved.Id }));
        Assert.AreEqual("42501", delete.SqlState);
    }

    [TestMethod]
    public async Task AFamilysKidsIdKitPdfAndExportAreKeptAsReceived()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiryId = await NewInquiryAsync(host);

        // The export's shape (version, PIN token, salt, encrypted data), with synthetic values.
        var export = Encoding.UTF8.GetBytes(
            "<data><version>1</version><a>c3ludGhldGljLXRva2Vu</a><b>c3ludGhldGljLXNhbHQ=</b><c>c3ludGhldGljLWNpcGhlcnRleHQ=</c></data>");
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, inquiryId);
        document.AttachFile(Guid.NewGuid(), "notes.txt", 10);
        Assert.IsTrue(string.IsNullOrEmpty(document.Description));
        var token = Guid.NewGuid();
        document.AttachFile(token, "KidsIdKitExport (1).xml", export.Length);
        Assert.AreEqual(DocumentValues.KidsIdKitExportDescription, document.Description, "Says what it is (DOC-6).");
        document.AttachFile(Guid.NewGuid(), "photo.jpg", 10);
        Assert.IsTrue(string.IsNullOrEmpty(document.Description), "Choosing another file takes the text away.");
        document.AttachFile(token, "KidsIdKitExport (1).xml", export.Length);
        document.Description += ". Sent by the father.";
        document.AttachFile(Guid.NewGuid(), "photo.jpg", 10);
        Assert.AreEqual("Sent by the father.", document.Description, "What was typed after it stays.");
        document.Description = null;
        document.AttachFile(token, "KidsIdKitExport (1).xml", export.Length);
        document.Source = "From the family";
        Uploads.Register(token, intake, new MemoryStream(export), export.Length);
        var saved = await document.SaveAsync();
        Assert.AreEqual("application/octet-stream", saved.ContentType, "Downloaded, never shown in the browser.");
        Assert.AreEqual(DocumentValues.KidsIdKitExportDescription, saved.Description);

        var dal = new DocumentDal(TestDatabase.SessionsFor(intake), new PostgresDocumentStore(TestDatabase.SessionsFor(intake)), new NoMalwareScanner());
        using var copy = new MemoryStream();
        Assert.IsTrue(await dal.CopyContentToAsync(saved.Id, copy));
        CollectionAssert.AreEqual(export, copy.ToArray());

        // A typed description stays; the PDF is an ordinary PDF, shown in the browser.
        var typed = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, inquiryId);
        typed.Description = "Export from the father's phone";
        typed.AttachFile(Guid.NewGuid(), "KidsIdKitExport.xml", export.Length);
        Assert.AreEqual("Export from the father's phone", typed.Description);
        var pdf = await UploadAsync(host, intake, RecordRef.Inquiry, inquiryId, "Sample-Child.pdf", Encoding.ASCII.GetBytes("%PDF-1.7 synthetic"));
        Assert.IsTrue(DocumentValues.IsShownInline(pdf.ContentType));
        Assert.IsFalse(DocumentValues.IsKidsIdKitExport("export.xml"));
        Assert.IsFalse(DocumentValues.IsKidsIdKitExport("KidsIdKitExport.pdf"));
    }

    [TestMethod]
    public async Task ProgramsAndOversizedFilesAreRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, await NewInquiryAsync(host));
        Assert.IsFalse(document.IsValid, "a file is required");
        document.AttachFile(Guid.NewGuid(), "setup.exe", 10);
        Assert.IsFalse(document.IsValid);
        document.AttachFile(Guid.NewGuid(), "big.mp4", document.MaxUploadBytes + 1);
        Assert.IsFalse(document.IsValid);
        document.AttachFile(Guid.NewGuid(), "fine.pdf", 10);
        Assert.IsTrue(document.IsValid, document.BrokenRulesCollection.ToString());
    }

    [TestMethod]
    public async Task AStreamOfTheWrongLengthIsRefused()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiryId = await NewInquiryAsync(host);
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, inquiryId);
        var token = Guid.NewGuid();
        document.AttachFile(token, "short.pdf", 100);
        Uploads.Register(token, intake, new MemoryStream(new byte[60]), 100);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => document.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);

        var list = await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Inquiry, inquiryId);
        Assert.IsEmpty(list);
    }

    [TestMethod]
    public async Task AnUploadTokenWorksOnlyForItsUser()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var other = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, await NewInquiryAsync(host));
        var token = Guid.NewGuid();
        document.AttachFile(token, "a.pdf", 3);
        Uploads.Register(token, other, new MemoryStream([1, 2, 3]), 3);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => document.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    /// <summary>DOC-1: one file, several records; visible through any of them; never left with no link.</summary>
    [TestMethod]
    public async Task AFileCanBeLinkedToSeveralRecords()
    {
        var intake = await TestData.CreateUserAsync("intake");
        var person = await TestData.CreatePersonAsync("Linnea", "Okonkwo-Sato");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiryId = await NewInquiryAsync(host);
        var saved = await UploadAsync(host, intake, RecordRef.Inquiry, inquiryId, "letter.pdf", [1, 2, 3, 4]);

        await host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(saved.Id, RecordRef.Person, person, true);
        var onPerson = await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Person, person);
        Assert.AreEqual(saved.Id, onPerson.Single().Id);

        await host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(saved.Id, RecordRef.Inquiry, inquiryId, false);
        var fetched = await host.GetDataPortal<DocumentEdit>().PortalFetchAsync(saved.Id);
        Assert.AreEqual(person, fetched.Links.Single().RecordId);

        var ex = await Assert.ThrowsAsync<DataPortalException>(
            () => host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(saved.Id, RecordRef.Person, person, false));
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    /// <summary>A document on a case is visible only to those who can see the case.</summary>
    [TestMethod]
    public async Task AFileFollowsItsRecordsVisibility()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var outsider = await TestData.CreateUserAsync("case_worker");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(worker)))
            documentId = (await UploadAsync(host, worker, RecordRef.Case, caseId, "case.pdf", [9, 9])).Id;

        await using var other = HostFor(await SignInAsync(outsider));
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => other.GetDataPortal<DocumentEdit>().PortalFetchAsync(documentId));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
        var dal = new DocumentDal(TestDatabase.SessionsFor(outsider), new PostgresDocumentStore(TestDatabase.SessionsFor(outsider)), new NoMalwareScanner());
        Assert.IsFalse(await dal.CopyContentToAsync(documentId, Stream.Null));
    }

    /// <summary>DOC-3: viewing is logged; downloading needs the Download permission and is logged too.</summary>
    [TestMethod]
    public async Task DownloadsNeedThePermissionAndAreLogged()
    {
        var plain = await TestData.CreateUserAsync("intake");
        var downloader = await TestData.CreateUserAsync("intake", "download");
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(plain)))
            documentId = (await UploadAsync(host, plain, RecordRef.Inquiry, await NewInquiryAsync(host), "photo.jpg", [1, 2])).Id;

        DocumentFiles FilesFor(Guid user)
        {
            var sessions = TestDatabase.SessionsFor(user);
            return new DocumentFiles(new DocumentDal(sessions, new PostgresDocumentStore(sessions), new NoMalwareScanner()),
                new AuditDal(sessions, new FixedUserContext(user, null), TestDatabase.AppDataSource));
        }

        var plainPrincipal = await SignInAsync(plain);
        Assert.AreEqual(FileOpenResult.Ok, (await FilesFor(plain).OpenAsync(documentId, FileUse.ViewInBrowser, plainPrincipal)).Result);
        Assert.AreEqual(FileOpenResult.DownloadNotAllowed, (await FilesFor(plain).OpenAsync(documentId, FileUse.Download, plainPrincipal)).Result);
        Assert.AreEqual(FileOpenResult.Ok, (await FilesFor(downloader).OpenAsync(documentId, FileUse.Download, await SignInAsync(downloader))).Result);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var actions = (await connection.QueryAsync<(Guid User, string Action)>(
            "SELECT user_id, action FROM audit.access_log WHERE record_type = 'document' AND @documentId = ANY(record_ids) ORDER BY id",
            new { documentId })).ToList();
        CollectionAssert.IsSubsetOf(new[]
        {
            (plain, AccessAction.ViewFile),
            (plain, AccessAction.AccessDenied),
            (downloader, AccessAction.Download),
        }, actions);
    }

    [TestMethod]
    public async Task AnEmailFileIsShownAsText()
    {
        var intake = await TestData.CreateUserAsync("intake");
        const string eml = """
            From: Synthetic Sender <sender@example.org>
            To: Intake <intake@example.org>
            Subject: Test message
            Date: Tue, 8 Dec 2026 10:00:00 -0600
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="b1"

            --b1
            Content-Type: text/html; charset=utf-8

            <p>Hello <b>there</b><script>alert(1)</script></p>
            --b1
            Content-Type: application/pdf; name="flyer.pdf"
            Content-Disposition: attachment; filename="flyer.pdf"
            Content-Transfer-Encoding: base64

            JVBERi0xLjQK
            --b1--
            """;
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(intake)))
            documentId = (await UploadAsync(host, intake, RecordRef.Inquiry, await NewInquiryAsync(host), "message.eml",
                Encoding.UTF8.GetBytes(eml.ReplaceLineEndings("\r\n")))).Id;

        var sessions = TestDatabase.SessionsFor(intake);
        var files = new DocumentFiles(new DocumentDal(sessions, new PostgresDocumentStore(sessions), new NoMalwareScanner()),
            new AuditDal(sessions, new FixedUserContext(intake, null), TestDatabase.AppDataSource));
        var preview = await files.ReadEmailAsync(documentId, await SignInAsync(intake));
        Assert.IsNotNull(preview);
        Assert.AreEqual("Test message", preview.Subject);
        Assert.Contains("sender@example.org", preview.From);
        Assert.Contains("Hello", preview.Body!);
        Assert.DoesNotContain("<", preview.Body!);
        Assert.AreEqual("flyer.pdf", preview.Attachments.Single().FileName);
    }

    [TestMethod]
    public async Task DocumentDetailsCanBeCorrected()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var saved = await UploadAsync(host, intake, RecordRef.Inquiry, await NewInquiryAsync(host), "a.pdf", [5]);
        var hash = saved.Sha256;
        saved.Description = "Corrected";
        saved.Classification = DocumentValues.Sensitive;
        saved = await saved.SaveAsync();
        var fetched = await host.GetDataPortal<DocumentEdit>().PortalFetchAsync(saved.Id);
        Assert.AreEqual("Corrected", fetched.Description);
        Assert.AreEqual(DocumentValues.Sensitive, fetched.Classification);
        Assert.AreEqual(hash, fetched.Sha256);
    }

    /// <summary>A file that only claims to be an email shows no preview, and doesn't break the page.</summary>
    [TestMethod]
    public async Task ADamagedEmailFileHasNoPreview()
    {
        var intake = await TestData.CreateUserAsync("intake");
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(intake)))
            documentId = (await UploadAsync(host, intake, RecordRef.Inquiry, await NewInquiryAsync(host), "renamed.msg",
                Encoding.UTF8.GetBytes("not an Outlook file"))).Id;
        var sessions = TestDatabase.SessionsFor(intake);
        var files = new DocumentFiles(new DocumentDal(sessions, new PostgresDocumentStore(sessions), new NoMalwareScanner()),
            new AuditDal(sessions, new FixedUserContext(intake, null), TestDatabase.AppDataSource));
        Assert.IsNull(await files.ReadEmailAsync(documentId, await SignInAsync(intake)));
    }

    /// <summary>Only types the browser shows safely are served inline; nothing is logged as viewed otherwise.</summary>
    [TestMethod]
    public async Task OtherTypesAreNotShownInTheBrowser()
    {
        var intake = await TestData.CreateUserAsync("intake");
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(intake)))
            documentId = (await UploadAsync(host, intake, RecordRef.Inquiry, await NewInquiryAsync(host), "report.docx", [1, 2, 3])).Id;
        var sessions = TestDatabase.SessionsFor(intake);
        var files = new DocumentFiles(new DocumentDal(sessions, new PostgresDocumentStore(sessions), new NoMalwareScanner()),
            new AuditDal(sessions, new FixedUserContext(intake, null), TestDatabase.AppDataSource));
        Assert.AreEqual(FileOpenResult.NotViewable, (await files.OpenAsync(documentId, FileUse.ViewInBrowser, await SignInAsync(intake))).Result);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(0L, await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM audit.access_log WHERE action = 'view-file' AND @documentId = ANY(record_ids)", new { documentId }));
    }

    /// <summary>A case file would reach everyone who can see the new record, so only a Director may link it elsewhere.</summary>
    [TestMethod]
    public async Task OnlyADirectorCanLinkACaseFileElsewhere()
    {
        var worker = await TestData.CreateUserAsync("case_worker");
        var director = await TestData.CreateUserAsync("director");
        var person = await TestData.CreatePersonAsync("Teodora", "Vasquez-Lind");
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, worker);
        Guid documentId;
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            documentId = (await UploadAsync(host, worker, RecordRef.Case, caseId, "case-notes.pdf", [5, 6])).Id;
            var ex = await Assert.ThrowsAsync<DataPortalException>(
                () => host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(documentId, RecordRef.Person, person, true));
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        await using var directorHost = HostFor(await SignInAsync(director));
        await directorHost.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(documentId, RecordRef.Person, person, true);
        var onPerson = await directorHost.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Person, person);
        Assert.AreEqual(documentId, onPerson.Single().Id);
    }

    /// <summary>A browser upload (a stream that can't seek) is taken in before the transaction starts.</summary>
    [TestMethod]
    public async Task ABrowserStyleStreamIsStoredExactly()
    {
        var intake = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(intake));
        var inquiryId = await NewInquiryAsync(host);
        var bytes = RandomNumberGenerator.GetBytes(1_300_000);
        bytes[0] = 0; // never by chance the start of a program (DOC-5)
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, inquiryId);
        var token = Guid.NewGuid();
        document.AttachFile(token, "scan.jpg", bytes.Length);
        Uploads.Register(token, intake, new ForwardOnlyStream(bytes), bytes.Length);
        var saved = await document.SaveAsync();
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), saved.Sha256);

        var tooLong = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Inquiry, inquiryId);
        token = Guid.NewGuid();
        tooLong.AttachFile(token, "scan2.jpg", 100);
        Uploads.Register(token, intake, new ForwardOnlyStream(new byte[150]), 100);
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => tooLong.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 7000));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}