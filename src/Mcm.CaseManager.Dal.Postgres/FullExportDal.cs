using System.Text;
using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The full export (ADM-3). It holds everything, so only a Director with the Export permission
/// who may see every case and inquiry can make one: a Director who takes part in a case (TEAM-11)
/// can't, as the export would show them their own file. Tables go out with PostgreSQL's COPY as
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
                   THEN 'A full export holds every case and inquiry, and some are hidden from you (for example, one you take part in). Ask another Director.'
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

        // Every table the application may read in MCM's schemas, except the ones left out on purpose.
        var tables = (await s.Connection.QueryAsync<string>(s.Command("""
            SELECT table_schema || '.' || table_name
              FROM information_schema.tables
             WHERE table_schema IN ('mcm', 'audit') AND table_type = 'BASE TABLE'
               AND has_table_privilege(quote_ident(table_schema) || '.' || quote_ident(table_name), 'SELECT')
               AND NOT (table_schema || '.' || table_name) = ANY(@excluded)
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

        var documents = await s.Connection.QueryAsync<(Guid Id, string FileName)>(s.Command(
            "SELECT id, file_name FROM mcm.document ORDER BY id", null, ct));
        int files = 0, missing = 0;
        foreach (var (id, fileName) in documents)
        {
            await using var entry = createEntry($"files/{id}/{SafeName(fileName)}");
            if (await store.CopyToAsync(id, entry, ct))
                files++;
            else
                missing++;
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

    /// <summary>A file name that is safe in a zip on any system: no folders, no reserved characters.</summary>
    internal static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));
        var safe = new string([.. name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)]).Trim(' ', '.');
        return safe.Length == 0 ? "file" : safe;
    }
}
