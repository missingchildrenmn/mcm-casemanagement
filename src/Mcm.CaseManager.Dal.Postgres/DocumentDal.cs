using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Document metadata and links, read and changed only through <c>mcm.can_see_document</c> and
/// the linked records' own checks. Bytes go through the <see cref="IDocumentStore"/> in the
/// same session, so a document, its first link and its bytes are saved together.
/// </summary>
public sealed class DocumentDal(DbSessionFactory sessions, IDocumentStore store, IMalwareScanner scanner) : IDocumentDal
{
    private const long DefaultMaxMegabytes = 100;

    /// <summary>Whether the user may see the record a link (alias l) points to.</summary>
    private const string LinkVisibleSql = """
        CASE WHEN l.team_record_id IS NOT NULL THEN mcm.can_see_team_record(@userId, l.team_kind, l.team_record_id)
             ELSE mcm.can_see_link(@userId, l.person_id, l.inquiry_id, l.case_id) END
        """;

    public async Task<DocumentData?> GetAsync(Guid documentId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<DocumentRow>(s.Command("""
            SELECT d.id AS "Id", d.file_name AS "FileName", d.content_type AS "ContentType", d.size_bytes AS "SizeBytes",
                   d.sha256 AS "Sha256", d.description AS "Description", d.source AS "Source",
                   d.document_date AS "DocumentDate", d.classification AS "Classification",
                   u.display_name AS "UploadedByName", d.uploaded_at AS "UploadedAt", d.xmin::text::bigint AS "Version",
                   mcm.can_edit_document(@userId, d.id) AS "CanEdit", d.malware_scan = 'clean' AS "MalwareScanned"
              FROM mcm.document d
              LEFT JOIN mcm.app_user u ON u.id = d.uploaded_by
             WHERE d.id = @documentId AND mcm.can_see_document(@userId, d.id)
            """, new { userId = s.UserId, documentId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        // Only the links to records this user may see are shown.
        var links = await s.Connection.QueryAsync<LinkRow>(s.Command($"""
            SELECT l.person_id AS "PersonId", l.inquiry_id AS "InquiryId", l.case_id AS "CaseId",
                   l.team_kind AS "TeamKind", l.team_record_id AS "TeamRecordId",
                   CASE WHEN l.team_kind IN ('consent', 'publicity', 'finding') THEN mcm.case_record_case(l.team_kind, l.team_record_id)
                        ELSE l.case_id END AS "CaseOf",
                   CASE WHEN l.team_record_id IS NOT NULL THEN mcm.team_record_label(l.team_kind, l.team_record_id)
                        ELSE {TaskDal.RecordLabelSql("l.person_id", "l.inquiry_id", "l.case_id")} END AS "Label"
              FROM mcm.document_link l
             WHERE l.document_id = @documentId AND {LinkVisibleSql}
             ORDER BY l.created_at
            """, new { userId = s.UserId, documentId }, ct));
        await s.CommitAsync(ct);
        return new DocumentData(row.Id, row.FileName, row.ContentType, row.SizeBytes, row.Sha256, row.Description,
            row.Source, TaskDal.Date(row.DocumentDate), row.Classification, row.UploadedByName, InquiryDal.Utc(row.UploadedAt),
            [.. links.Select(l => new DocumentLinkData(RecordRef.From(l.PersonId, l.InquiryId, l.CaseId, l.TeamKind, l.TeamRecordId)!, l.Label ?? "—", l.CaseOf))],
            row.Version, row.CanEdit, row.MalwareScanned);
    }

    public async Task<DocumentInsertResult> InsertAsync(DocumentData document, RecordRef link, Stream content, long length, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(content);
        var max = await GetMaxUploadBytesAsync(ct);
        if (length > max)
            throw new ChangeRefusedException($"This file is larger than the limit of {max / (1024 * 1024)} MB.");

        // A browser upload arrives slowly; take it into a temporary file (deleted when closed)
        // first, so no transaction is held open while it comes in.
        await using var buffered = content.CanSeek ? null : await BufferAsync(content, length, ct);
        var source = buffered ?? content;
        // The user must be able to add a file to the record before it is scanned, so a refusal
        // is never recorded against a record they can't see. Checked again below, in the
        // transaction that stores the file.
        await using (var pre = await sessions.BeginAsync(ct))
            await EnsureCanAddFileAsync(pre, link, ct);
        // DOC-5: checked before the transaction starts, so nothing about a refused file is stored
        // and no transaction is held open during the scan.
        await CheckFileAsync(source, ct);

        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanAddFileAsync(s, link, ct);

        var row = await s.Connection.QuerySingleAsync<InsertRow>(s.Command("""
            INSERT INTO mcm.document (file_name, content_type, size_bytes, description, source, document_date,
                                      classification, uploaded_by, malware_scan, malware_scanned_at)
            VALUES (@FileName, @ContentType, @length, @Description, @Source, @DocumentDate::date, @Classification, @userId,
                    CASE WHEN @scanned THEN 'clean' ELSE 'not_scanned' END, CASE WHEN @scanned THEN now() END)
            RETURNING id AS "Id", uploaded_at AS "UploadedAt"
            """, ScanArgs(Args(document, s.UserId, length), scanner.Enabled), ct));
        var (sha256, size) = await store.PutAsync(row.Id, source, length, ct);
        var version = await s.Connection.ExecuteScalarAsync<long>(s.Command("""
            UPDATE mcm.document SET sha256 = @sha256, size_bytes = @size WHERE id = @id
            RETURNING xmin::text::bigint
            """, new { id = row.Id, sha256, size }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.document_link (document_id, person_id, inquiry_id, case_id, team_kind, team_record_id, linked_by)
            VALUES (@id, @PersonId, @InquiryId, @CaseId, @TeamKind, @TeamRecordId, @userId)
            """, new { id = row.Id, link.PersonId, link.InquiryId, link.CaseId, link.TeamKind, link.TeamRecordId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new DocumentInsertResult(row.Id, sha256, size, InquiryDal.Utc(row.UploadedAt), version, scanner.Enabled);
    }

    public async Task<long> UpdateAsync(DocumentData document, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await using var s = await sessions.BeginAsync(ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.document
               SET description = @Description, source = @Source, document_date = @DocumentDate::date,
                   classification = @Classification
             WHERE id = @Id AND xmin::text::bigint = @Version AND mcm.can_edit_document(@userId, id)
            RETURNING xmin::text::bigint
            """, Args(document, s.UserId, document.SizeBytes), ct));
        if (version is null)
        {
            var editable = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_document(@userId, @Id)", new { userId = s.UserId, document.Id }, ct));
            throw editable
                ? new ConcurrencyException("Someone else saved this document's details after you opened them. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This document doesn't exist, or you can't change it.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task AddLinkAsync(Guid documentId, RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureEditableAsync(s, documentId, ct);
        await EnsureNotTeamFileAsync(s, documentId, record, ct);
        await TaskDal.EnsureRecordVisibleAsync(s, record, ct);
        // A new link shows the file to everyone who can see that record. For a sensitive file, or
        // one from a case or a source-protected tip, that may be many more people, so only a
        // Director may do it.
        var restricted = await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT d.classification = 'sensitive'
                   OR EXISTS (SELECT 1 FROM mcm.document_link l
                               WHERE l.document_id = d.id
                                 AND (l.case_id IS NOT NULL
                                      OR EXISTS (SELECT 1 FROM mcm.inquiry_tip t
                                                  WHERE t.inquiry_id = l.inquiry_id AND t.source_protected)))
              FROM mcm.document d WHERE d.id = @documentId
            """, new { documentId }, ct));
        if (restricted && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("This file is sensitive or comes from a case or a protected tip. Only a Director can link it to another record.");
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.document_link (document_id, person_id, inquiry_id, case_id, linked_by)
            VALUES (@documentId, @PersonId, @InquiryId, @CaseId, @userId)
            ON CONFLICT DO NOTHING
            """, new { documentId, record.PersonId, record.InquiryId, record.CaseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task RemoveLinkAsync(Guid documentId, RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureEditableAsync(s, documentId, ct);
        await EnsureNotTeamFileAsync(s, documentId, record, ct);
        await TaskDal.EnsureRecordVisibleAsync(s, record, ct);
        // Lock the document's links so two removals can't leave it with none.
        var links = await s.Connection.ExecuteScalarAsync<long>(s.Command(
            "SELECT count(*) FROM (SELECT 1 FROM mcm.document_link WHERE document_id = @documentId FOR UPDATE) x",
            new { documentId }, ct));
        if (links <= 1)
            throw new ChangeRefusedException("This is the document's only link. Link it to another record first.");
        await s.Connection.ExecuteAsync(s.Command("""
            DELETE FROM mcm.document_link
             WHERE document_id = @documentId
               AND person_id IS NOT DISTINCT FROM @PersonId AND inquiry_id IS NOT DISTINCT FROM @InquiryId
               AND case_id IS NOT DISTINCT FROM @CaseId
            """, new { documentId, record.PersonId, record.InquiryId, record.CaseId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentListItemData>> ListForRecordAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<DocumentRow>(s.Command($"""
            SELECT d.id AS "Id", d.file_name AS "FileName", d.content_type AS "ContentType", d.size_bytes AS "SizeBytes",
                   d.description AS "Description", d.document_date AS "DocumentDate", d.classification AS "Classification",
                   d.uploaded_at AS "UploadedAt", u.display_name AS "UploadedByName"
              FROM mcm.document d
              JOIN mcm.document_link l ON l.document_id = d.id
              LEFT JOIN mcm.app_user u ON u.id = d.uploaded_by
             WHERE l.person_id IS NOT DISTINCT FROM @PersonId AND l.inquiry_id IS NOT DISTINCT FROM @InquiryId
               AND l.case_id IS NOT DISTINCT FROM @CaseId
               AND l.team_kind IS NOT DISTINCT FROM @TeamKind AND l.team_record_id IS NOT DISTINCT FROM @TeamRecordId
               AND {LinkVisibleSql}
             ORDER BY d.uploaded_at DESC, d.id DESC
            """, new { userId = s.UserId, record.PersonId, record.InquiryId, record.CaseId, record.TeamKind, record.TeamRecordId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new DocumentListItemData(r.Id, r.FileName, r.ContentType, r.SizeBytes, r.Description,
            TaskDal.Date(r.DocumentDate), r.Classification, InquiryDal.Utc(r.UploadedAt), r.UploadedByName))];
    }

    public async Task<TeamRecordData?> GetTeamRecordAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!record.IsTeam)
            throw new ArgumentException("A team record or a consent form is needed.", nameof(record));
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<TeamRow>(s.Command("""
            SELECT mcm.team_record_label(@kind, @id) AS "Label", mcm.team_record_person(@kind, @id) AS "PersonId",
                   mcm.can_edit_team_record(@userId, @kind, @id) AS "CanEdit"
             WHERE mcm.can_see_team_record(@userId, @kind, @id)
            """, new { userId = s.UserId, kind = record.Kind, id = record.Id }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new TeamRecordData(record, row.Label ?? "—", row.PersonId ?? Guid.Empty, row.CanEdit);
    }

    public async Task<bool> CopyContentToAsync(Guid documentId, Stream destination, CancellationToken ct = default)
    {
        // The check is its own short transaction: the copy, which may wait on a slow client,
        // must not hold a transaction open (the store reads one chunk per transaction).
        await using (var s = await sessions.BeginAsync(ct))
        {
            var visible = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_document(@userId, @documentId)", new { userId = s.UserId, documentId }, ct));
            await s.CommitAsync(ct);
            if (!visible)
                return false;
        }
        return await store.CopyToAsync(documentId, destination, ct);
    }

    public async Task<Guid?> GetCaseOfAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Kind == RecordRef.Case)
            return record.Id;
        if (!RecordRef.IsCaseRecordKind(record.Kind))
            return null;
        await using var s = await sessions.BeginAsync(ct);
        var caseId = await s.Connection.ExecuteScalarAsync<Guid?>(s.Command(
            "SELECT mcm.case_record_case(@kind, @id)", new { kind = record.Kind, id = record.Id }, ct));
        await s.CommitAsync(ct);
        return caseId;
    }

    public async Task<long> GetMaxUploadBytesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var value = await s.Connection.ExecuteScalarAsync<string?>(s.Command(
            "SELECT value FROM mcm.setting WHERE name = 'max_upload_mb'", null, ct));
        await s.CommitAsync(ct);
        var megabytes = long.TryParse(value, out var mb) && mb > 0 ? mb : DefaultMaxMegabytes;
        return megabytes * 1024 * 1024;
    }

    /// <summary>
    /// DOC-5: refuses a program or script whatever its name, then has the scanner check the file.
    /// Leaves the stream where it started, for the store.
    /// </summary>
    private async Task CheckFileAsync(Stream source, CancellationToken ct)
    {
        var start = source.Position;
        var header = new byte[ProgramSignatures.HeaderLength];
        var got = 0;
        int read;
        while (got < header.Length && (read = await source.ReadAsync(header.AsMemory(got), ct)) > 0)
            got += read;
        if (ProgramSignatures.LooksLikeProgram(header.AsSpan(0, got)))
            throw new ChangeRefusedException("This file is a program or script, which can't be uploaded, whatever its name.");
        source.Position = start;
        if (scanner.Enabled)
        {
            await scanner.ScanAsync(source, ct);
            source.Position = start;
        }
    }

    private static Task EnsureCanAddFileAsync(DbSession s, RecordRef link, CancellationToken ct)
        => link.IsTeam ? EnsureCanAddTeamFileAsync(s, link, ct) : TaskDal.EnsureRecordVisibleAsync(s, link, ct);

    private static DynamicParameters ScanArgs(DynamicParameters args, bool scanned)
    {
        args.Add("scanned", scanned);
        return args;
    }

    private static async Task<FileStream> BufferAsync(Stream content, long length, CancellationToken ct)
    {
        var file = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            // One byte past the declared length is enough to tell the store the stream was too long.
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while (total <= length && (read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length + 1 - total)), ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
            }
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static async Task EnsureCanAddTeamFileAsync(DbSession s, RecordRef record, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_team_record(@userId, @kind, @id)", new { userId = s.UserId, kind = record.Kind, id = record.Id }, ct)))
            throw new RecordNotFoundException("That record doesn't exist, or you can't add files to it.");
    }

    /// <summary>
    /// A file on a team record stays only there: linking it elsewhere would show a screening
    /// result or a reference letter to whoever sees the other record (TEAM-18, TEAM-22).
    /// </summary>
    private static async Task EnsureNotTeamFileAsync(DbSession s, Guid documentId, RecordRef record, CancellationToken ct)
    {
        if (record.IsTeam || await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.document_link WHERE document_id = @documentId AND team_record_id IS NOT NULL)",
                new { documentId }, ct)))
            throw new ChangeRefusedException("A file on a team record, a consent form or publicity stays only there.");
    }

    private static async Task EnsureEditableAsync(DbSession s, Guid documentId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_document(@userId, @documentId)", new { userId = s.UserId, documentId }, ct)))
            throw new RecordNotFoundException("This document doesn't exist, or you can't change it.");
    }

    private static DynamicParameters Args(DocumentData d, Guid? userId, long length)
    {
        var args = new DynamicParameters(new
        {
            d.Id,
            d.FileName,
            d.ContentType,
            d.Description,
            d.Source,
            DocumentDate = d.DocumentDate?.ToDateTime(TimeOnly.MinValue),
            d.Classification,
            d.Version,
        });
        args.Add("userId", userId);
        args.Add("length", length);
        return args;
    }

    private sealed class InsertRow
    {
        public Guid Id { get; set; }
        public DateTime UploadedAt { get; set; }
    }

    private sealed class TeamRow
    {
        public string? Label { get; set; }
        // Publicity is about a case, not one person.
        public Guid? PersonId { get; set; }
        public bool CanEdit { get; set; }
    }

    private sealed class LinkRow
    {
        public Guid? PersonId { get; set; }
        public Guid? InquiryId { get; set; }
        public Guid? CaseId { get; set; }
        public string? TeamKind { get; set; }
        public Guid? TeamRecordId { get; set; }
        public Guid? CaseOf { get; set; }
        public string? Label { get; set; }
    }

    private sealed class DocumentRow
    {
        public Guid Id { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string ContentType { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public byte[]? Sha256 { get; set; }
        public string? Description { get; set; }
        public string? Source { get; set; }
        public DateTime? DocumentDate { get; set; }
        public string Classification { get; set; } = "standard";
        public string? UploadedByName { get; set; }
        public DateTime UploadedAt { get; set; }
        public long Version { get; set; }
        public bool CanEdit { get; set; } = true;
        public bool MalwareScanned { get; set; }
    }
}
