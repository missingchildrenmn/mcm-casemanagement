using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Documents;

/// <summary>
/// A file and what is known about it (DOC-1, DOC-4): description, source, date of the document
/// and access classification. A new document is linked to the record it was added on; it can
/// later be linked to more (<see cref="DocumentLinkCommand"/>). The file itself never changes
/// once stored; its SHA-256 shows that.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class DocumentEdit : BusinessBase<DocumentEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "File")]
    public partial string FileName { get; private set; }

    public partial string ContentType { get; private set; }

    public partial long SizeBytes { get; private set; }

    /// <summary>The SHA-256 of the stored bytes, in hex (DOC-4); empty until saved.</summary>
    public partial string Sha256 { get; private set; }

    [Display(Name = "Description")]
    [StringLength(4000)]
    public partial string? Description { get; set; }

    [Display(Name = "Where it came from")]
    [StringLength(500)]
    public partial string? Source { get; set; }

    [Display(Name = "Date of the document")]
    public partial DateTime? DocumentDate { get; set; }

    [Display(Name = "Classification")]
    public partial string Classification { get; set; }

    public partial string? UploadedByName { get; private set; }

    public partial DateTimeOffset UploadedAt { get; private set; }

    public partial long Version { get; private set; }

    /// <summary>
    /// Whether the user may change the details: false for a file on someone's training seen by
    /// the person themselves, or on a Director's own record (checked again in SQL).
    /// </summary>
    public partial bool CanEditDetails { get; private set; }

    /// <summary>DOC-5: whether the scanner checked the file when it was uploaded.</summary>
    public partial bool MalwareScanned { get; private set; }

    /// <summary>The records this document is linked to that the user may see.</summary>
    public partial DocumentLinkList Links { get; private set; }

    /// <summary>For a new document: the upload waiting in <see cref="DocumentUploads"/>.</summary>
    public partial Guid UploadToken { get; private set; }

    /// <summary>For a new document: the record it is being added on.</summary>
    public partial string? NewLinkKind { get; private set; }

    public partial Guid? NewLinkId { get; private set; }

    public partial string? NewLinkLabel { get; private set; }

    /// <summary>For a new document: the largest file accepted (DOC-9).</summary>
    public partial long MaxUploadBytes { get; private set; }

    /// <summary>
    /// Attaches the chosen file to a new document. The stream stays with
    /// <see cref="DocumentUploads"/> until the document is saved.
    /// </summary>
    public void AttachFile(Guid uploadToken, string fileName, long sizeBytes)
    {
        if (!IsNew)
            throw new InvalidOperationException("A stored document's file never changes.");
        var name = DocumentValues.CleanFileName(fileName);
        LoadProperty(FileNameProperty, name);
        LoadProperty(ContentTypeProperty, DocumentValues.ContentTypeFor(name));
        LoadProperty(SizeBytesProperty, sizeBytes);
        // Through SetProperty, so the rules on the file run and the object is dirty.
        SetProperty(UploadTokenProperty, uploadToken);
        // DOC-6: say what a KidsIdKit export is, since nobody can open it here.
        // Choosing another file instead takes that text away again, keeping anything typed after it.
        var description = ReadProperty(DescriptionProperty);
        if (DocumentValues.IsKidsIdKitExport(name) && string.IsNullOrWhiteSpace(description))
            SetProperty(DescriptionProperty, DocumentValues.KidsIdKitExportDescription);
        else if (!DocumentValues.IsKidsIdKitExport(name)
                 && description?.StartsWith(DocumentValues.KidsIdKitExportDescription, StringComparison.Ordinal) == true)
            SetProperty(DescriptionProperty, HelpRequestEdit.Clean(description[DocumentValues.KidsIdKitExportDescription.Length..].TrimStart('.', ' ')));
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new FileRule(UploadTokenProperty, FileNameProperty, SizeBytesProperty, MaxUploadBytesProperty));
        BusinessRules.AddRule(new OneOfRule(ClassificationProperty, DocumentValues.Classifications, allowEmpty: false, "Choose a classification."));
        BusinessRules.AddRule(new NotInFutureRule(DocumentDateProperty, "The document's date can't be in the future."));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(DocumentEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(DocumentEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(DocumentEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    /// <summary>
    /// A new document on a record the user may see (person, inquiry or case), or on a team
    /// member's training, screening or reference the user may add files to (Directors, not on
    /// their own record).
    /// </summary>
    [Create]
    private async Task Create(string recordKind, Guid recordId, [Inject] ITaskDal records, [Inject] IDocumentDal documents,
        [Inject] IChildDataPortal<DocumentLinkList> linksPortal, [Inject] IAuditDal audit)
    {
        LoadProperty(MaxUploadBytesProperty, await documents.GetMaxUploadBytesAsync());
        var record = new RecordRef(DocumentValues.CheckKind(recordKind), recordId);
        string? label;
        if (record.IsTeam)
            label = await documents.GetTeamRecordAsync(record) is { CanAddFiles: true } team ? team.Label : null;
        else
            label = await records.GetRecordLabelAsync(record);
        if (label is null)
            throw new RecordNotFoundException("That record doesn't exist, or you can't add files to it.");
        // The upload screen shows the record's name or number.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: record.Kind, RecordIds: [record.Id],
            CaseId: await documents.GetCaseOfAsync(record), Detail: "new file"));
        LoadProperty(NewLinkKindProperty, record.Kind);
        LoadProperty(NewLinkIdProperty, record.Id);
        LoadProperty(NewLinkLabelProperty, label);
        LoadProperty(ClassificationProperty, DocumentValues.Standard);
        LoadProperty(CanEditDetailsProperty, true);
        LoadProperty(LinksProperty, await linksPortal.FetchChildAsync(Array.Empty<DocumentLinkData>()));
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IDocumentDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<DocumentLinkList> linksPortal)
    {
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "document", RecordIds: [id], Detail: "not found or not visible"));
            throw new RecordNotFoundException("This document doesn't exist, or you can't see it.");
        }
        Load(data);
        LoadProperty(LinksProperty, await linksPortal.FetchChildAsync(data.Links));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "document", RecordIds: [id],
            CaseId: data.Links.Select(l => l.CaseId ?? l.Record.CaseId).FirstOrDefault(c => c is not null)));
        await BusinessRules.CheckRulesAsync();
    }

    private void Load(DocumentData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(FileNameProperty, data.FileName);
        LoadProperty(ContentTypeProperty, data.ContentType);
        LoadProperty(SizeBytesProperty, data.SizeBytes);
        LoadProperty(Sha256Property, data.Sha256 is null ? string.Empty : Convert.ToHexStringLower(data.Sha256));
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(DocumentDateProperty, data.DocumentDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ClassificationProperty, data.Classification);
        LoadProperty(UploadedByNameProperty, data.UploadedByName);
        LoadProperty(UploadedAtProperty, data.UploadedAt);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(CanEditDetailsProperty, data.CanEdit);
        LoadProperty(MalwareScannedProperty, data.MalwareScanned);
    }

    [Insert]
    private async Task Insert([Inject] IDocumentDal dal, [Inject] DocumentUploads uploads, [Inject] IUserContext user,
        [Inject] IAuditDal audit, [Inject] IChildDataPortal<DocumentLinkList> linksPortal)
    {
        var upload = uploads.Take(ReadProperty(UploadTokenProperty), user.UserId)
            ?? throw new ChangeRefusedException("The chosen file is no longer available. Choose it again.");
        var link = new RecordRef(ReadProperty(NewLinkKindProperty)!, ReadProperty(NewLinkIdProperty)!.Value);
        await using var content = upload.Content;
        DocumentInsertResult result;
        try
        {
            result = await dal.InsertAsync(ToData(), link, content, upload.Length);
        }
        catch (MalwareFoundException ex)
        {
            // DOC-5: the refusal is recorded against the record the file was for, with the
            // scanner's name for what it found (never the file name or its content).
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: link.Kind,
                RecordIds: [link.Id], CaseId: await dal.GetCaseOfAsync(link), Detail: "upload refused: malware " + ex.Threat));
            throw new ChangeRefusedException(ex.Message);
        }
        catch (MalwareScanFailedException ex)
        {
            throw new ChangeRefusedException(ex.Message);
        }
        LoadProperty(IdProperty, result.Id);
        LoadProperty(Sha256Property, Convert.ToHexStringLower(result.Sha256));
        LoadProperty(SizeBytesProperty, result.SizeBytes);
        LoadProperty(UploadedAtProperty, result.UploadedAt);
        LoadProperty(VersionProperty, result.Version);
        LoadProperty(MalwareScannedProperty, result.MalwareScanned);
        LoadProperty(LinksProperty, await linksPortal.FetchChildAsync(
            (IReadOnlyList<DocumentLinkData>)[new DocumentLinkData(link, ReadProperty(NewLinkLabelProperty) ?? "—")]));
    }

    [Update]
    private async Task Update([Inject] IDocumentDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));

    private DocumentData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(FileNameProperty), ReadProperty(ContentTypeProperty), ReadProperty(SizeBytesProperty),
        null, HelpRequestEdit.Clean(ReadProperty(DescriptionProperty)), HelpRequestEdit.Clean(ReadProperty(SourceProperty)),
        ReadProperty(DocumentDateProperty) is { } date ? DateOnly.FromDateTime(date) : null,
        ReadProperty(ClassificationProperty), null, default, [], ReadProperty(VersionProperty));

    /// <summary>
    /// A new document needs a file, within the size limit (DOC-9), and not a program or script
    /// (DOC-5 in part). The data layer checks the size again when it stores the file.
    /// </summary>
    private sealed class FileRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _fileName;
        private readonly Csla.Core.IPropertyInfo _size;
        private readonly Csla.Core.IPropertyInfo _max;

        public FileRule(Csla.Core.IPropertyInfo token, Csla.Core.IPropertyInfo fileName, Csla.Core.IPropertyInfo size, Csla.Core.IPropertyInfo max)
            : base(token)
        {
            _fileName = fileName;
            _size = size;
            _max = max;
            InputProperties.Add(token);
            InputProperties.Add(fileName);
            InputProperties.Add(size);
            InputProperties.Add(max);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.Target is DocumentEdit { IsNew: false })
                return;
            if (context.InputPropertyValues[PrimaryProperty!] is not Guid token || token == Guid.Empty)
                context.AddErrorResult("Choose a file, or take a photo.");
            else if (context.InputPropertyValues[_fileName] is string name && DocumentValues.IsBlocked(name))
                context.AddErrorResult("Program and script files can't be uploaded.");
            else if (context.InputPropertyValues[_max] is long max && max > 0 && context.InputPropertyValues[_size] is long size && size > max)
                context.AddErrorResult($"This file is {DocumentValues.FormatSize(size)}; the limit is {DocumentValues.FormatSize(max)}.");
            else if (context.InputPropertyValues[_size] is 0L)
                context.AddErrorResult("This file is empty.");
        }
    }
}
