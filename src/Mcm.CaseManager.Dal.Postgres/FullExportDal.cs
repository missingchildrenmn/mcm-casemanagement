using System.Text;
using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The full export (ADM-3), for Directors with the Export permission. It holds everything, so it
/// can include records the app otherwise hides from the Director making it: their own person
/// record, a case they take part in, their own team records (TEAM-11). That is allowed (decided
/// 2026-12-14), but not a PEP file about them (PEP-10): that Director is refused; <see cref="CheckAsync"/> says when it
/// happens, so the page can say so and the access log records it. The check asks the same
/// visibility functions the app uses. The snapshot is one long transaction for the
/// whole download (it holds a connection, and holds back vacuum, until the last byte is sent). Tables go out with PostgreSQL's COPY as
/// CSV, files through the document store, all in one repeatable-read snapshot.
/// </summary>
public sealed class FullExportDal(DbSessionFactory sessions, IDocumentStore store) : IFullExportDal
{
    private const string RefusalSql = """
        SELECT CASE
                 WHEN NOT mcm.user_has_role(@userId, 'director') THEN 'A full export is for Directors.'
                 WHEN NOT mcm.user_has_role(@userId, 'export') THEN 'A full export needs the Export permission. Ask the Administrator.'
                 -- PEP-10 has no exception: a designation (or a request for one, current or
                 -- past) is never shown to its person, and leaving rows out wouldn't do: the
                 -- change log holds copies. Every PEP row has an insert entry there, so the
                 -- change log alone finds them all. The message doesn't say why, as that would
                 -- tell them.
                 WHEN EXISTS (SELECT 1 FROM audit.change_log c
                               WHERE c.table_name IN ('mcm.pep', 'mcm.pep_request', 'mcm.pep_link', 'mcm.pep_record',
                                                      'mcm.pep_note', 'mcm.pep_summary', 'mcm.pep_highlight')
                                 -- Every person the account is or ever was linked to, so
                                 -- unlinking it first doesn't get round this.
                                 AND coalesce(c.new_values, c.old_values) ->> 'person_id' IN (
                                     SELECT u.person_id::text FROM mcm.app_user u WHERE u.id = @userId AND u.person_id IS NOT NULL
                                     UNION
                                     SELECT h.new_values ->> 'person_id' FROM audit.change_log h
                                      WHERE h.table_name = 'mcm.app_user' AND h.record_id = @userId
                                        AND h.new_values ->> 'person_id' IS NOT NULL))
                   THEN 'This account can''t make a full export. Ask another Director with the Export permission; if there is none, the Administrator can give the permission to one.'
               END
        """;

    // Records an exporting Director can't see anywhere else in the app (all of them about the
    // Director: TEAM-11). False for anyone else, who may not export at all. (The PEP clause can't
    // be true for an allowed export, since a Director with a PEP file about them is refused; it
    // stays so the check covers every kind of hidden record.)
    private const string HiddenSql = """
        SELECT mcm.user_has_role(@userId, 'director') AND mcm.user_has_role(@userId, 'export')
           AND (EXISTS (SELECT 1 FROM mcm.case_file c WHERE NOT mcm.can_see_case(@userId, c.id))
            OR EXISTS (SELECT 1 FROM mcm.inquiry i WHERE NOT mcm.can_see_inquiry(@userId, i.id))
            OR EXISTS (SELECT 1 FROM mcm.person p WHERE NOT mcm.can_see_client_data(@userId, p.id))
            OR EXISTS (SELECT 1 FROM mcm.document d WHERE NOT mcm.can_see_document(@userId, d.id))
            OR EXISTS (SELECT 1 FROM mcm.person_screening x WHERE NOT mcm.can_see_team_record(@userId, 'screening', x.id))
            OR EXISTS (SELECT 1 FROM mcm.person_reference x WHERE NOT mcm.can_see_team_record(@userId, 'reference', x.id))
            OR EXISTS (SELECT 1 FROM mcm.person_incident x WHERE NOT mcm.can_see_team_record(@userId, 'incident', x.id))
            OR EXISTS (SELECT 1 FROM mcm.person_training x WHERE NOT mcm.can_see_team_record(@userId, 'training', x.id))
            OR EXISTS (SELECT 1 FROM mcm.person_milestone x WHERE NOT mcm.can_see_milestones(@userId, x.person_id))
            OR EXISTS (SELECT 1 FROM mcm.pep x WHERE NOT mcm.can_see_pep_file(@userId, x.person_id)))
        """;

    public async Task<FullExportCheck> CheckAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginSnapshotAsync(ct);
        var refusal = await s.Connection.ExecuteScalarAsync<string?>(s.Command(RefusalSql, new { userId = s.UserId }, ct));
        var hidden = refusal is null && await s.Connection.ExecuteScalarAsync<bool>(s.Command(HiddenSql, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new FullExportCheck(refusal, hidden);
    }

    public async Task<string?> RefusalAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var refusal = await s.Connection.ExecuteScalarAsync<string?>(s.Command(RefusalSql, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return refusal;
    }

    public async Task<FullExportManifest> ExportAsync(Func<string, Stream> createEntry, Func<bool, Task>? starting = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(createEntry);
        await using var s = await sessions.BeginSnapshotAsync(ct);
        if (await s.Connection.ExecuteScalarAsync<string?>(s.Command(RefusalSql, new { userId = s.UserId }, ct)) is { } refusal)
            throw new ChangeRefusedException(refusal);
        // Decided in the snapshot that is exported, so what the access log says matches what goes out.
        var hidden = await s.Connection.ExecuteScalarAsync<bool>(s.Command(HiddenSql, new { userId = s.UserId }, ct));
        if (starting is not null)
            await starting(hidden);
        var snapshotAt = await s.Connection.ExecuteScalarAsync<DateTime>(s.Command("SELECT now()", null, ct));

        // Every table in MCM's schemas, except the ones left out on purpose. One the application
        // can't read fails the export, rather than leaving a hole in it.
        var tables = (await s.Connection.QueryAsync<(string Name, string Quoted)>(s.Command("""
            SELECT n.nspname || '.' || c.relname, quote_ident(n.nspname) || '.' || quote_ident(c.relname)
              FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname IN ('mcm', 'audit') AND c.relkind IN ('r', 'p') AND NOT c.relispartition
               AND NOT (n.nspname || '.' || c.relname) = ANY(@excluded)
             ORDER BY 1
            """, new { excluded = FullExportValues.Excluded.ToArray() }, ct))).ToList();

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var (table, quoted) in tables)
            await CopyAsync(s, $"COPY {quoted} TO STDOUT WITH (FORMAT csv, HEADER)", createEntry($"data/{table}.csv"), utf8, ct);
        // What each column is, so the CSVs can be read without this app. (COPY takes no
        // parameters; the names left out are this class's own constants.)
        await CopyAsync(s, $"""
            COPY (SELECT table_schema, table_name, ordinal_position, column_name, data_type, is_nullable
                    FROM information_schema.columns
                   WHERE table_schema IN ('mcm', 'audit')
                     AND NOT (table_schema || '.' || table_name) = ANY (ARRAY[{string.Join(", ", FullExportValues.Excluded.Select(e => "'" + e + "'"))}])
                     AND (table_schema, table_name) IN (SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE')
                   ORDER BY 1, 2, 3)
              TO STDOUT WITH (FORMAT csv, HEADER)
            """, createEntry("data/_columns.csv"), utf8, ct);

        // A document with no stored bytes gets no entry (an empty file would look like a real one);
        // the README lists it.
        var documents = await s.Connection.QueryAsync<(Guid Id, string FileName, bool HasBytes)>(s.Command("""
            SELECT d.id, d.file_name, EXISTS (SELECT 1 FROM mcm.document_chunk k WHERE k.document_id = d.id)
              FROM mcm.document d ORDER BY d.id
            """, null, ct));
        var files = 0;
        List<Guid> missing = [];
        foreach (var (id, fileName, hasBytes) in documents)
        {
            if (!hasBytes)
            {
                missing.Add(id);
                continue;
            }
            await using var entry = createEntry($"files/{id}/{SafeName(fileName)}");
            if (!await store.CopyToAsync(id, entry, ct))
                throw new InvalidOperationException("A file's bytes went missing during the export.");
            files++;
        }
        await s.CommitAsync(ct);
        return new FullExportManifest([.. tables.Select(t => t.Name)], files, missing, new DateTimeOffset(DateTime.SpecifyKind(snapshotAt, DateTimeKind.Utc)), hidden);
    }

    private static async Task CopyAsync(DbSession s, string copySql, Stream entry, Encoding encoding, CancellationToken ct)
    {
        await using var writer = new StreamWriter(entry, encoding);
        using var reader = await s.Connection.BeginTextExportAsync(copySql, ct);
        var buffer = new char[64 * 1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
            await writer.WriteAsync(buffer.AsMemory(0, read), ct);
    }

    private static readonly HashSet<string> ReservedNames = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            .. new[] { "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "¹", "²", "³" }.SelectMany(n => new[] { "COM" + n, "LPT" + n })],
        StringComparer.OrdinalIgnoreCase);

    private const int MaxName = 150;

    /// <summary>A file name that is safe in a zip on any system: no folders, no reserved characters or names.</summary>
    public static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));
        var safe = new string([.. name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)]).Trim(' ', '.');
        if (safe.Length == 0)
            return "file";
        // Short enough for any system's path limit, keeping the extension.
        if (safe.Length > MaxName)
        {
            var extension = Path.GetExtension(safe);
            extension = extension.Length > 20 ? "" : extension;
            safe = safe[..(MaxName - extension.Length)].TrimEnd(' ', '.') + extension;
        }
        // Windows can't create a file named after a device, with any extension.
        var stem = safe.Split('.')[0];
        return ReservedNames.Contains(stem) ? "_" + safe : safe;
    }
}
