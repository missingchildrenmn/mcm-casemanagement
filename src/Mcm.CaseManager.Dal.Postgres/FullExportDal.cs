using System.Text;
using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The full export (ADM-3). It holds everything, so only a Director with the Export permission
/// who may see every record can make one: a Director who takes part in a case, or has a team or
/// PEP file of their own (TEAM-11, PEP-10), can't, as the export would show it to them. The check
/// asks the same visibility functions the app uses, for every case, inquiry, person, document,
/// team record and PEP file. Tables go out with PostgreSQL's COPY as
/// CSV, files through the document store, all in one repeatable-read snapshot.
/// </summary>
public sealed class FullExportDal(DbSessionFactory sessions, IDocumentStore store) : IFullExportDal
{
    private const string RefusalSql = """
        SELECT CASE
                 WHEN NOT mcm.user_has_role(@userId, 'director') THEN 'A full export is for Directors.'
                 WHEN NOT mcm.user_has_role(@userId, 'export') THEN 'A full export needs the Export permission. Ask the Administrator.'
                 WHEN EXISTS (SELECT 1 FROM mcm.case_file c WHERE NOT mcm.can_see_case(@userId, c.id))
                   OR EXISTS (SELECT 1 FROM mcm.inquiry i WHERE NOT mcm.can_see_inquiry(@userId, i.id))
                   OR EXISTS (SELECT 1 FROM mcm.person p WHERE p.merged_into IS NULL AND NOT mcm.can_see_person(@userId, p.id))
                   OR EXISTS (SELECT 1 FROM mcm.document d WHERE NOT mcm.can_see_document(@userId, d.id))
                   OR EXISTS (SELECT 1 FROM mcm.person_screening x WHERE NOT mcm.can_see_team_record(@userId, 'screening', x.id))
                   OR EXISTS (SELECT 1 FROM mcm.person_reference x WHERE NOT mcm.can_see_team_record(@userId, 'reference', x.id))
                   OR EXISTS (SELECT 1 FROM mcm.person_incident x WHERE NOT mcm.can_see_team_record(@userId, 'incident', x.id))
                   OR EXISTS (SELECT 1 FROM mcm.person_training x WHERE NOT mcm.can_see_team_record(@userId, 'training', x.id))
                   OR EXISTS (SELECT 1 FROM mcm.person_milestone x WHERE NOT mcm.can_see_milestones(@userId, x.person_id))
                   OR EXISTS (SELECT 1 FROM mcm.pep x JOIN mcm.person p ON p.id = x.person_id
                               WHERE p.merged_into IS NULL AND NOT mcm.can_see_pep_file(@userId, x.person_id))
                   THEN 'A full export holds every record, and some are hidden from you (for example, a case you take part in, or your own file). Ask another Director.'
               END
        """;

    public async Task<string?> RefusalAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var refusal = await s.Connection.ExecuteScalarAsync<string?>(s.Command(RefusalSql, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return refusal;
    }

    public async Task<FullExportManifest> ExportAsync(Func<string, Stream> createEntry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(createEntry);
        await using var s = await sessions.BeginSnapshotAsync(ct);
        if (await s.Connection.ExecuteScalarAsync<string?>(s.Command(RefusalSql, new { userId = s.UserId }, ct)) is { } refusal)
            throw new ChangeRefusedException(refusal);
        var snapshotAt = await s.Connection.ExecuteScalarAsync<DateTime>(s.Command("SELECT now()", null, ct));

        // Every table in MCM's schemas, except the ones left out on purpose. One the application
        // can't read fails the export, rather than leaving a hole in it.
        var tables = (await s.Connection.QueryAsync<string>(s.Command("""
            SELECT n.nspname || '.' || c.relname
              FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname IN ('mcm', 'audit') AND c.relkind IN ('r', 'p') AND NOT c.relispartition
               AND NOT (n.nspname || '.' || c.relname) = ANY(@excluded)
             ORDER BY 1
            """, new { excluded = FullExportValues.Excluded.ToArray() }, ct))).ToList();

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var table in tables)
        {
            var (schema, name) = (table[..table.IndexOf('.', StringComparison.Ordinal)], table[(table.IndexOf('.', StringComparison.Ordinal) + 1)..]);
            await CopyAsync(s, $"COPY \"{schema}\".\"{name}\" TO STDOUT WITH (FORMAT csv, HEADER)", createEntry($"data/{table}.csv"), utf8, ct);
        }
        // What each column is, so the CSVs can be read without this app.
        await CopyAsync(s, $"""
            COPY (SELECT table_schema, table_name, ordinal_position, column_name, data_type, is_nullable
                    FROM information_schema.columns
                   WHERE (table_schema || '.' || table_name) IN ({string.Join(", ", tables.Select(t => "'" + t + "'"))})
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
        return new FullExportManifest(tables, files, missing, new DateTimeOffset(DateTime.SpecifyKind(snapshotAt, DateTimeKind.Utc)));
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
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).Select(i => $"COM{i}"), .. Enumerable.Range(1, 9).Select(i => $"LPT{i}")],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>A file name that is safe in a zip on any system: no folders, no reserved characters or names.</summary>
    public static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));
        var safe = new string([.. name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)]).Trim(' ', '.');
        if (safe.Length == 0)
            return "file";
        // Windows can't create a file named after a device, with any extension.
        var stem = safe.Split('.')[0];
        return ReservedNames.Contains(stem) ? "_" + safe : safe;
    }
}
