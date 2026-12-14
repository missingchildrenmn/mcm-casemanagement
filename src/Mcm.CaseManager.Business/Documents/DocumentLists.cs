using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Documents;

/// <summary>A record a document is linked to.</summary>
[CslaImplementProperties]
public partial class DocumentLinkInfo : ReadOnlyBase<DocumentLinkInfo>
{
    /// <summary>person, inquiry or case; or training, screening or reference.</summary>
    public partial string RecordKind { get; private set; }
    public partial Guid RecordId { get; private set; }
    public partial string Label { get; private set; }

    [FetchChild]
    private void FetchChild(DocumentLinkData data)
    {
        LoadProperty(RecordKindProperty, data.Record.Kind);
        LoadProperty(RecordIdProperty, data.Record.Id);
        LoadProperty(LabelProperty, data.Label);
    }
}

/// <summary>The records a document is linked to that the user may see.</summary>
public partial class DocumentLinkList : ReadOnlyListBase<DocumentLinkList, DocumentLinkInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<DocumentLinkData> links, [Inject] IChildDataPortal<DocumentLinkInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var link in links)
                Add(await childPortal.FetchChildAsync(link));
        }
        IsReadOnly = true;
    }
}

/// <summary>One document in a record's list.</summary>
[CslaImplementProperties]
public partial class DocumentInfo : ReadOnlyBase<DocumentInfo>
{
    public partial Guid Id { get; private set; }
    public partial string FileName { get; private set; }
    public partial string ContentType { get; private set; }
    public partial long SizeBytes { get; private set; }
    public partial string? Description { get; private set; }
    public partial DateTime? DocumentDate { get; private set; }
    public partial string Classification { get; private set; }
    public partial DateTimeOffset UploadedAt { get; private set; }
    public partial string? UploadedByName { get; private set; }

    [FetchChild]
    private void FetchChild(DocumentListItemData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(FileNameProperty, data.FileName);
        LoadProperty(ContentTypeProperty, data.ContentType);
        LoadProperty(SizeBytesProperty, data.SizeBytes);
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(DocumentDateProperty, data.DocumentDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ClassificationProperty, data.Classification);
        LoadProperty(UploadedAtProperty, data.UploadedAt);
        LoadProperty(UploadedByNameProperty, data.UploadedByName);
    }
}

/// <summary>The documents linked to one record, newest first; access-logged.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class DocumentList : ReadOnlyListBase<DocumentList, DocumentInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(DocumentList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    [Fetch]
    private async Task Fetch(
        string recordKind,
        Guid recordId,
        [Inject] IDocumentDal dal,
        [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<DocumentInfo> childPortal)
    {
        var record = new RecordRef(DocumentValues.CheckKind(recordKind), recordId);
        var rows = await dal.ListForRecordAsync(record);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.Search, RecordType: "document", RecordIds: [.. rows.Select(r => r.Id)],
                CaseId: await dal.GetCaseOfAsync(record), Detail: $"documents on {record.Kind} {record.Id}"));
    }
}

/// <summary>Links a document to another record, or removes a link (DOC-1).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class DocumentLinkCommand : CommandBase<DocumentLinkCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(DocumentLinkCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    [Execute]
    private async Task Execute(Guid documentId, string recordKind, Guid recordId, bool add, [Inject] IDocumentDal dal)
    {
        var record = new RecordRef(TaskValues.CheckLinkKind(recordKind), recordId);
        if (add)
            await dal.AddLinkAsync(documentId, record);
        else
            await dal.RemoveLinkAsync(documentId, record);
        LoadProperty(DoneProperty, true);
    }
}
