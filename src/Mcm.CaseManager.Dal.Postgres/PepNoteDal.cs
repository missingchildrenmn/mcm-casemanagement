using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The Directors' own material on a PEP's file (PEP-12, PEP-13, PEP-14). Access is
/// mcm.can_see_pep_note / can_edit_pep_note and mcm.can_see_pep_material.
/// </summary>
public sealed class PepNoteDal(DbSessionFactory sessions) : IPepNoteDal
{
    private const string SelectSql = """
        SELECT n.id AS "Id", n.person_id AS "PersonId",
               coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "PersonName",
               n.title AS "Title", n.body AS "Body", n.visibility AS "Visibility",
               u.display_name AS "WrittenByName", n.written_at AS "WrittenAt",
               (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'pep_note' AND l.team_record_id = n.id)::int AS "FileCount",
               mcm.can_edit_pep_note(@userId, n.id) AS "CanEdit",
               n.xmin::text::bigint AS "Version"
          FROM mcm.pep_note n
          JOIN mcm.person p ON p.id = n.person_id
          LEFT JOIN mcm.app_user u ON u.id = n.written_by
        """;

    private const string CanAddSql = "SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @personId)";

    public async Task<IReadOnlyList<PepNoteData>?> ListAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.can_see_pep_file(@userId, @personId)",
                new { personId, userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = (await s.Connection.QueryAsync<Row>(s.Command($"""
            {SelectSql}
             WHERE n.person_id = @personId AND mcm.can_see_pep_note(@userId, n.id)
             ORDER BY n.written_at DESC
            """, new { personId, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<PepNoteData?> GetAsync(Guid noteId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command($"""
            {SelectSql}
             WHERE n.id = @noteId AND mcm.can_see_pep_note(@userId, n.id)
            """, new { noteId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<bool> CanAddAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var may = await s.Connection.ExecuteScalarAsync<bool>(s.Command(CanAddSql, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return may;
    }

    public async Task<(Guid Id, long Version)> AddAsync(PepNoteUpdate note, CancellationToken ct = default)
    {
        Check(note.Title, note.Body, note.Visibility);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(CanAddSql, new { personId = note.PersonId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("There is no file for this person that you can add to.");
        var row = await s.Connection.QuerySingleAsync<(Guid Id, long Version)>(s.Command("""
            INSERT INTO mcm.pep_note (person_id, title, body, visibility, written_by)
            VALUES (@PersonId, @Title, @Body, @Visibility, @userId)
            RETURNING id, xmin::text::bigint
            """, Args(note, s.UserId), ct));
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(PepNoteUpdate note, CancellationToken ct = default)
    {
        Check(note.Title, note.Body, note.Visibility);
        await using var s = await sessions.BeginAsync(ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.pep_note SET title = @Title, body = @Body, visibility = @Visibility
             WHERE id = @Id AND person_id = @PersonId AND xmin::text::bigint = @Version AND mcm.can_edit_pep_note(@userId, id)
            RETURNING xmin::text::bigint
            """, Args(note, s.UserId), ct));
        if (version is null)
        {
            var editable = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_pep_note(@userId, @Id)", new { userId = s.UserId, note.Id }, ct));
            throw editable
                ? new ConcurrencyException("Someone else saved this note after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This note doesn't exist, or you can't change it.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<PepSummaryData?> GetSummaryAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleAsync<SummaryRow>(s.Command("""
            SELECT mcm.can_see_pep_file(@userId, @personId) AS "CanSeeFile",
                   mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @personId) AS "CanEdit",
                   x.summary AS "Summary", x.visibility AS "Visibility", x.version AS "Version",
                   x.id IS NOT NULL AND mcm.can_see_pep_material(@userId, @personId, x.visibility) AS "CanSee"
              FROM (SELECT 1) one
              LEFT JOIN (SELECT s.id, s.summary, s.visibility, s.xmin::text::bigint AS version
                           FROM mcm.pep_summary s WHERE s.person_id = @personId) x ON true
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        if (!row.CanSeeFile)
            return null;
        // Someone who may not see the summary learns nothing about it, not even that it exists.
        return row.CanSee
            ? new PepSummaryData(personId, row.Summary, row.Visibility!, row.CanEdit, row.Version ?? 0)
            : new PepSummaryData(personId, null, PepNoteValues.DirectorsOnly, row.CanEdit, 0);
    }

    public async Task<long> SaveSummaryAsync(Guid personId, string summary, string visibility, long version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        summary = summary.Trim();
        if (summary.Length > 10000)
            throw new ChangeRefusedException("The summary is too long.");
        CheckVisibility(visibility);
        await using var s = await sessions.BeginAsync(ct);
        // Lock the person, so two first summaries are written one at a time.
        if (await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command(
                """
                SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, id)
                  FROM mcm.person WHERE id = @personId FOR UPDATE
                """,
                new { personId, userId = s.UserId }, ct)) != true)
            throw new RecordNotFoundException("There is no file for this person that you can change.");
        long? saved = version == 0
            ? await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
                INSERT INTO mcm.pep_summary (person_id, summary, visibility)
                SELECT @personId, @summary, @visibility
                 WHERE NOT EXISTS (SELECT 1 FROM mcm.pep_summary WHERE person_id = @personId)
                RETURNING xmin::text::bigint
                """, new { personId, summary, visibility }, ct))
            : await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
                UPDATE mcm.pep_summary SET summary = @summary, visibility = @visibility
                 WHERE person_id = @personId AND xmin::text::bigint = @version
                RETURNING xmin::text::bigint
                """, new { personId, summary, visibility, version }, ct));
        if (saved is null)
            throw new ConcurrencyException("Someone else saved the summary after you opened it. Reload to see their changes, then make yours again.");
        await s.CommitAsync(ct);
        return saved.Value;
    }

    private static void Check(string title, string? body, string visibility)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ChangeRefusedException("Give the note a title.");
        if (title.Trim().Length > 200 || body?.Trim().Length > 8000)
            throw new ChangeRefusedException("Something is too long.");
        CheckVisibility(visibility);
    }

    private static void CheckVisibility(string visibility)
    {
        if (visibility is not (PepNoteValues.Shared or PepNoteValues.DirectorsOnly))
            throw new ChangeRefusedException("Choose who sees it.");
    }

    private static object Args(PepNoteUpdate n, Guid? userId) => new
    {
        n.Id,
        n.PersonId,
        Title = n.Title.Trim(),
        Body = string.IsNullOrWhiteSpace(n.Body) ? null : n.Body.Trim(),
        n.Visibility,
        n.Version,
        userId,
    };

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Body { get; set; }
        public string Visibility { get; set; } = string.Empty;
        public string? WrittenByName { get; set; }
        public DateTime WrittenAt { get; set; }
        public int FileCount { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }

        public PepNoteData ToData() => new(Id, PersonId, PersonName, Title, Body, Visibility, WrittenByName,
            new DateTimeOffset(DateTime.SpecifyKind(WrittenAt, DateTimeKind.Utc)), FileCount, CanEdit, Version);
    }

    private sealed class SummaryRow
    {
        public bool CanSeeFile { get; set; }
        public bool CanEdit { get; set; }
        public string? Summary { get; set; }
        public string? Visibility { get; set; }
        public long? Version { get; set; }
        public bool CanSee { get; set; }
    }
}
