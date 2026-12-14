namespace Mcm.CaseManager.Dal;

/// <summary>
/// Documents (requirements DOC-1 to DOC-4, DOC-9). Metadata and links live in the database; the
/// bytes go through <see cref="IDocumentStore"/>. A document is visible to whoever may see at
/// least one record it is linked to (<c>mcm.can_see_document</c>).
/// </summary>
public interface IDocumentDal
{
    Task<DocumentData?> GetAsync(Guid documentId, CancellationToken ct = default);

    /// <summary>
    /// Stores a new document, its bytes and its first link in one transaction. Throws
    /// <see cref="RecordNotFoundException"/> if the user can't see the record to link it to, and
    /// <see cref="ChangeRefusedException"/> if the file is larger than the size limit (DOC-9) or
    /// shorter or longer than <paramref name="length"/>.
    /// </summary>
    Task<DocumentInsertResult> InsertAsync(DocumentData document, RecordRef link, Stream content, long length, CancellationToken ct = default);

    /// <summary>Updates the description, source, date and classification. The file never changes.</summary>
    Task<long> UpdateAsync(DocumentData document, CancellationToken ct = default);

    /// <summary>Links a visible document to another visible record (DOC-1).</summary>
    Task AddLinkAsync(Guid documentId, RecordRef record, CancellationToken ct = default);

    /// <summary>Removes a link; the last link can't be removed (the document would be visible to nobody).</summary>
    Task RemoveLinkAsync(Guid documentId, RecordRef record, CancellationToken ct = default);

    Task<IReadOnlyList<DocumentListItemData>> ListForRecordAsync(RecordRef record, CancellationToken ct = default);

    /// <summary>
    /// A team member's training, screening or reference that files hang on, or null if it doesn't
    /// exist or the user can't see it (training: Directors and the person; the rest: Directors).
    /// </summary>
    Task<TeamRecordData?> GetTeamRecordAsync(RecordRef record, CancellationToken ct = default);

    /// <summary>
    /// Copies a visible document's bytes to <paramref name="destination"/>. Returns false, writing
    /// nothing, if the document doesn't exist or the user can't see it.
    /// </summary>
    Task<bool> CopyContentToAsync(Guid documentId, Stream destination, CancellationToken ct = default);

    /// <summary>The case a record is or belongs to (a case, or a consent form on one), for the access log; else null.</summary>
    Task<Guid?> GetCaseOfAsync(RecordRef record, CancellationToken ct = default);

    /// <summary>The largest file accepted, in bytes (setting <c>max_upload_mb</c>).</summary>
    Task<long> GetMaxUploadBytesAsync(CancellationToken ct = default);
}

/// <summary>
/// Where file bytes are kept, keyed by document id (data-model.md "Documents"). The first store
/// is PostgreSQL; an object store can replace it without changing anything else.
/// </summary>
public interface IDocumentStore
{
    /// <summary>Stores the bytes, reading <paramref name="content"/> once, and returns their SHA-256 and length.</summary>
    Task<(byte[] Sha256, long Length)> PutAsync(Guid documentId, Stream content, long length, CancellationToken ct = default);

    /// <summary>Copies the bytes to <paramref name="destination"/>; false if there are none.</summary>
    Task<bool> CopyToAsync(Guid documentId, Stream destination, CancellationToken ct = default);
}

public sealed record DocumentData(
    Guid Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    byte[]? Sha256,
    string? Description,
    string? Source,
    DateOnly? DocumentDate,
    string Classification,
    string? UploadedByName,
    DateTimeOffset UploadedAt,
    IReadOnlyList<DocumentLinkData> Links,
    long Version,
    bool CanEdit = true,
    bool MalwareScanned = false);

/// <summary>A link from a document to a record the user may see, with the record's name or number.</summary>
/// <param name="CaseId">The case the record is or belongs to (a case, or a consent form on one), for the access log.</param>
public sealed record DocumentLinkData(RecordRef Record, string Label, Guid? CaseId = null);

/// <param name="CanAddFiles">A Director, and not the person themselves.</param>
public sealed record TeamRecordData(RecordRef Record, string Label, Guid PersonId, bool CanAddFiles);

public sealed record DocumentInsertResult(Guid Id, byte[] Sha256, long SizeBytes, DateTimeOffset UploadedAt, long Version, bool MalwareScanned = false);

public sealed record DocumentListItemData(
    Guid Id,
    string FileName,
    string ContentType,
    long SizeBytes,
    string? Description,
    DateOnly? DocumentDate,
    string Classification,
    DateTimeOffset UploadedAt,
    string? UploadedByName);
