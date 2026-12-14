using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Professionals (PRO-1, PRO-4 to PRO-7). Reading needs the intake role, checked in SQL; no
/// query here joins a case table (PRO-7). Connections and general notes are work information
/// shared with everyone who uses the directory (PRO-5, PRO-6), so they show for a protected
/// person too (TEAM-8); what follows the person rules is their non-work contact details and
/// anything about them as a client (PRO-7).
/// </summary>
public sealed class ProfessionalDal(DbSessionFactory sessions) : IProfessionalDal
{
    private const string ConnectionColumns = """
        o.id AS "Id", o.person_id AS "PersonId", o.organization_id AS "OrganizationId", g.name AS "OrganizationName",
        g.kind AS "OrganizationKind", o.title AS "Title", o.professional_type_id AS "ProfessionalTypeId",
        t.name AS "ProfessionalType", o.from_on AS "FromOn", o.to_on AS "ToOn", o.xmin::text::bigint AS "Version"
        """;

    private const string ConnectionFrom = """
          FROM mcm.person_organization o
          JOIN mcm.organization g ON g.id = o.organization_id
          LEFT JOIN mcm.professional_type t ON t.id = o.professional_type_id
        """;

    private const string NoteColumns = """
        n.id AS "Id", n.person_id AS "PersonId", n.text AS "Text", u.display_name AS "WrittenBy", n.written_at AS "WrittenAt",
        n.edited_at AS "EditedAt", (n.written_by = @userId OR mcm.user_has_role(@userId, 'director')) AS "CanChange"
        """;

    private const string Order = "ORDER BY (o.to_on IS NULL OR o.to_on >= mcm.local_today()) DESC, o.from_on DESC NULLS LAST, g.name";

    public async Task<PersonProfessionalData?> GetForPersonAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var canEdit = await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
            SELECT mcm.can_edit_person(@userId, p.id) FROM mcm.person p
             WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        if (canEdit is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var connections = await s.Connection.QueryAsync<ConnectionRow>(s.Command(
            $"SELECT {ConnectionColumns} {ConnectionFrom} WHERE o.person_id = @personId {Order}", new { personId }, ct));
        var notes = await s.Connection.QueryAsync<NoteRow>(s.Command($"""
            SELECT {NoteColumns} FROM mcm.professional_note n JOIN mcm.app_user u ON u.id = n.written_by
             WHERE n.person_id = @personId ORDER BY n.written_at DESC
            """, new { personId, userId = s.UserId }, ct));
        var contacts = await s.Connection.QuerySingleAsync<ContactsRow>(s.Command("""
            WITH items AS (
                SELECT 'case' AS kind, cp.case_id AS id,
                       coalesce(cp.from_on, (cp.created_at AT TIME ZONE 'America/Chicago')::date) AS on_date
                  FROM mcm.case_participant cp
                 WHERE cp.person_id = @personId AND mcm.can_see_case(@userId, cp.case_id)
                UNION ALL
                SELECT 'referral', r.id, r.referred_on
                  FROM mcm.referral r
                 WHERE r.contact_person_id = @personId AND mcm.can_see_referral(@userId, r.id)
                UNION ALL
                SELECT 'activity', a.id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date
                  FROM mcm.activity a
                 -- An interpreter, or the person a tip was passed to (TIP-3, PRO-2).
                 WHERE (a.interpreter_person_id = @personId OR a.agency_person_id = @personId)
                   AND mcm.can_see_activity(@userId, a.id))
            SELECT (count(DISTINCT id) FILTER (WHERE kind = 'case'))::int AS "Cases",
                   (count(*) FILTER (WHERE kind = 'referral'))::int AS "Referrals",
                   (count(*) FILTER (WHERE kind = 'activity'))::int AS "Activities",
                   min(on_date) AS "First", max(on_date) AS "Last"
              FROM items
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new PersonProfessionalData([.. connections.Select(c => c.ToData())], [.. notes.Select(n => n.ToData())], canEdit.Value,
            new ProfessionalContactsData(contacts.Cases, contacts.Referrals, contacts.Activities,
                contacts.First is { } first ? DateOnly.FromDateTime(first) : null,
                contacts.Last is { } last ? DateOnly.FromDateTime(last) : null));
    }

    public async Task<PersonOrganizationData?> GetConnectionAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ConnectionRow>(s.Command(
            $"""
            SELECT {ConnectionColumns} {ConnectionFrom}
              JOIN mcm.person p ON p.id = o.person_id
             WHERE o.id = @id AND p.merged_into IS NULL AND mcm.can_see_person(@userId, o.person_id)
            """,
            new { id, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> InsertConnectionAsync(PersonOrganizationData connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditPersonAsync(s, connection.PersonId, ct);
        await CheckChoicesAsync(s, connection, null, ct);
        var row = await s.Connection.QuerySingleAsync<(Guid, long)>(s.Command("""
            INSERT INTO mcm.person_organization (person_id, organization_id, title, professional_type_id, from_on, to_on)
            VALUES (@PersonId, @OrganizationId, @Title, @ProfessionalTypeId, @FromOn, @ToOn)
            RETURNING id, xmin::text::bigint
            """, Params(connection), ct));
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateConnectionAsync(PersonOrganizationData connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var s = await sessions.BeginAsync(ct);
        var personId = await LockConnectionAsync(s, connection.Id, ct);
        await EnsureCanEditPersonAsync(s, personId, ct);
        await CheckChoicesAsync(s, connection, connection.Id, ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.person_organization
               SET organization_id = @OrganizationId, title = @Title, professional_type_id = @ProfessionalTypeId,
                   from_on = @FromOn, to_on = @ToOn
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Params(connection), ct));
        if (version is null)
            throw new ConcurrencyException("Someone else changed this connection after you opened it. Reload to see their change, then make yours again.");
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<ConnectionChoicesData> GetChoicesAsync(Guid? connectionId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var args = new { id = connectionId };
        var organizations = await s.Connection.QueryAsync<LookupRow>(s.Command("""
            SELECT g.id AS "Id", g.name AS "Name" FROM mcm.organization g
             WHERE NOT g.retired OR EXISTS (SELECT 1 FROM mcm.person_organization o WHERE o.id = @id AND o.organization_id = g.id)
             ORDER BY lower(g.name)
            """, args, ct));
        var types = await s.Connection.QueryAsync<LookupRow>(s.Command("""
            SELECT t.id AS "Id", t.name AS "Name" FROM mcm.professional_type t
             WHERE NOT t.retired OR EXISTS (SELECT 1 FROM mcm.person_organization o WHERE o.id = @id AND o.professional_type_id = t.id)
             ORDER BY t.sort_order, t.name
            """, args, ct));
        await s.CommitAsync(ct);
        return new ConnectionChoicesData([.. organizations.Select(r => new LookupData(r.Id, r.Name, null))],
            [.. types.Select(r => new LookupData(r.Id, r.Name, null))]);
    }

    public async Task DeleteConnectionAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var personId = await LockConnectionAsync(s, id, ct);
        await EnsureCanEditPersonAsync(s, personId, ct);
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.contact_method SET person_organization_id = NULL WHERE person_organization_id = @id", new { id }, ct));
        await s.Connection.ExecuteAsync(s.Command("DELETE FROM mcm.person_organization WHERE id = @id", new { id }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<Guid> AddNoteAsync(Guid personId, string text, CancellationToken ct = default)
    {
        var clean = CleanNote(text);
        await using var s = await sessions.BeginAsync(ct);
        // On a professional the user may see, by someone who may see the directory.
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person p
                                WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
                                  AND mcm.is_professional(p.id)
                                  -- Nobody writes about themselves (TEAM-11).
                                  AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id = p.id))
                """, new { personId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That professional doesn't exist, or you can't see them.");
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.professional_note (person_id, text, written_by) VALUES (@personId, @clean, @userId) RETURNING id
            """, new { personId, clean, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UpdateNoteAsync(Guid noteId, string text, CancellationToken ct = default)
    {
        var clean = CleanNote(text);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanChangeNoteAsync(s, noteId, ct);
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.professional_note SET text = @clean, edited_at = now() WHERE id = @noteId AND text <> @clean",
            new { noteId, clean }, ct));
        await s.CommitAsync(ct);
    }

    public async Task DeleteNoteAsync(Guid noteId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanChangeNoteAsync(s, noteId, ct);
        await s.Connection.ExecuteAsync(s.Command("DELETE FROM mcm.professional_note WHERE id = @noteId", new { noteId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<DirectoryEntryData>> SearchDirectoryAsync(string query, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("You can't see the professional directory.");
        // People with any connection, current or past; by name (similar or partial, as person
        // search) or by the organization's name.
        var people = (await s.Connection.QueryAsync<(Guid Id, string Name, bool DoNotDisclose)>(s.Command("""
            WITH q AS (SELECT mcm.search_text(@query) AS t),
            scored AS (
                SELECT p.id, p.given_name, p.family_name,
                       CASE WHEN q.t = '' THEN 1.0 ELSE greatest(
                           CASE WHEN mcm.name_similarity(q.t, p.given_name || ' ' || p.family_name) >= 0.4
                                THEN mcm.name_similarity(q.t, p.given_name || ' ' || p.family_name) END,
                           CASE WHEN public.word_similarity(q.t, mcm.search_text(p.given_name || ' ' || p.family_name)) >= 0.6
                                THEN public.word_similarity(q.t, mcm.search_text(p.given_name || ' ' || p.family_name)) END,
                           CASE WHEN length(q.t) >= 2
                                 AND (' ' || mcm.search_text(p.given_name || ' ' || p.family_name)) LIKE '% ' || replace(replace(replace(q.t, '\', '\\'), '%', '\%'), '_', '\_') || '%'
                                THEN 0.9 END,
                           CASE WHEN length(q.t) >= 2 AND EXISTS (
                                    SELECT 1 FROM mcm.person_organization o JOIN mcm.organization g ON g.id = o.organization_id
                                     WHERE o.person_id = p.id AND strpos(mcm.search_text(g.name), q.t) > 0)
                                THEN 0.8 END) END AS score
                  FROM mcm.person p, q
                 WHERE p.merged_into IS NULL AND mcm.is_professional(p.id)
            )
            SELECT id, concat_ws(' ', nullif(given_name, ''), nullif(family_name, '')) AS name,
                   mcm.shows_do_not_disclose(@userId, id) AS do_not_disclose
              FROM scored
             WHERE score IS NOT NULL
             ORDER BY score DESC, family_name, given_name, id
             LIMIT @limit
            """, new { query, limit, userId = s.UserId }, ct))).ToList();
        var ids = people.Select(p => p.Id).ToArray();
        var connections = (await s.Connection.QueryAsync<ConnectionRow>(s.Command(
            $"SELECT {ConnectionColumns} {ConnectionFrom} WHERE o.person_id = ANY(@ids) {Order}", new { ids }, ct))).ToList();
        var contacts = (await s.Connection.QueryAsync<ContactRow>(s.Command("""
            SELECT c.person_id AS "PersonId", c.person_organization_id AS "PersonOrganizationId", c.kind AS "Kind", c.value AS "Value"
              FROM mcm.contact_method c
             WHERE c.person_id = ANY(@ids) AND c.person_organization_id IS NOT NULL AND c.is_current AND c.safety <> 'unsafe'
               -- For a protected person (TEAM-9), only what the team directory shows: phones and emails.
               AND (c.kind IN ('phone', 'email') OR mcm.can_see_client_data(@userId, c.person_id))
             ORDER BY c.is_preferred DESC, c.kind, c.value
            """, new { ids, userId = s.UserId }, ct))).ToList();
        var notes = (await s.Connection.QueryAsync<NoteRow>(s.Command($"""
            SELECT {NoteColumns} FROM mcm.professional_note n JOIN mcm.app_user u ON u.id = n.written_by
             WHERE n.person_id = ANY(@ids) ORDER BY n.written_at DESC
            """, new { ids, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        return [.. people.Select(p => new DirectoryEntryData(
            p.Id, p.Name,
            [.. connections.Where(c => c.PersonId == p.Id).Select(c => c.ToData())],
            [.. contacts.Where(c => c.PersonId == p.Id).Select(c => new WorkContactData(c.PersonOrganizationId, c.Kind, c.Value))],
            [.. notes.Where(n => n.PersonId == p.Id).Select(n => n.ToData())],
            p.DoNotDisclose))];
    }

    private static string CleanNote(string text)
    {
        var clean = text?.Trim() ?? string.Empty;
        if (clean.Length == 0)
            throw new ChangeRefusedException("A note needs some text.");
        if (clean.Length > 2000)
            throw new ChangeRefusedException("Keep a note to 2000 characters.");
        return clean;
    }

    private static object Params(PersonOrganizationData c) => new
    {
        c.Id,
        c.PersonId,
        c.OrganizationId,
        Title = string.IsNullOrWhiteSpace(c.Title) ? null : c.Title.Trim(),
        c.ProfessionalTypeId,
        FromOn = c.FromOn?.ToDateTime(TimeOnly.MinValue),
        ToOn = c.ToOn?.ToDateTime(TimeOnly.MinValue),
        c.Version,
    };

    private static async Task EnsureCanEditPersonAsync(DbSession s, Guid personId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person p
                                WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id))
                """, new { personId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That person doesn't exist, or you can't change their record.");
    }

    /// <summary>Locks a connection and returns its person.</summary>
    private static async Task<Guid> LockConnectionAsync(DbSession s, Guid id, CancellationToken ct)
        => await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command(
               "SELECT person_id FROM mcm.person_organization WHERE id = @id FOR UPDATE", new { id }, ct))
           ?? throw new RecordNotFoundException("That connection doesn't exist.");

    /// <summary>The organization and type exist; a retired one only if the connection already had it.</summary>
    private static async Task CheckChoicesAsync(DbSession s, PersonOrganizationData c, Guid? id, CancellationToken ct)
    {
        if (c.ToOn is { } to && c.FromOn is { } from && to < from)
            throw new ChangeRefusedException("The end date can't be before the start date.");
        var ok = await s.Connection.QuerySingleAsync<(bool Organization, bool Type)>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.organization g WHERE g.id = @OrganizationId
                              AND (NOT g.retired OR EXISTS (SELECT 1 FROM mcm.person_organization o
                                                             WHERE o.id = @id AND o.organization_id = g.id))),
                   @ProfessionalTypeId IS NULL OR EXISTS (SELECT 1 FROM mcm.professional_type t WHERE t.id = @ProfessionalTypeId
                              AND (NOT t.retired OR EXISTS (SELECT 1 FROM mcm.person_organization o
                                                             WHERE o.id = @id AND o.professional_type_id = t.id)))
            """, new { c.OrganizationId, c.ProfessionalTypeId, id }, ct));
        if (!ok.Organization)
            throw new ChangeRefusedException("Choose an organization from the list.");
        if (!ok.Type)
            throw new ChangeRefusedException("Choose a professional type from the list.");
    }

    private static async Task EnsureCanChangeNoteAsync(DbSession s, Guid noteId, CancellationToken ct)
    {
        var allowed = await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
            SELECT (n.written_by = @userId OR mcm.user_has_role(@userId, 'director')) AND mcm.can_see_person(@userId, n.person_id)
              FROM mcm.professional_note n WHERE n.id = @noteId FOR UPDATE
            """, new { noteId, userId = s.UserId }, ct));
        if (allowed is null)
            throw new RecordNotFoundException("That note doesn't exist.");
        if (!allowed.Value)
            throw new ChangeRefusedException("Only the note's author or a Director can change it.");
    }

    private sealed class ConnectionRow
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public Guid OrganizationId { get; set; }
        public string OrganizationName { get; set; } = string.Empty;
        public string OrganizationKind { get; set; } = string.Empty;
        public string? Title { get; set; }
        public Guid? ProfessionalTypeId { get; set; }
        public string? ProfessionalType { get; set; }
        public DateTime? FromOn { get; set; }
        public DateTime? ToOn { get; set; }
        public long Version { get; set; }

        public PersonOrganizationData ToData() => new(Id, PersonId, OrganizationId, OrganizationName, OrganizationKind, Title,
            ProfessionalTypeId, ProfessionalType,
            FromOn is { } f ? DateOnly.FromDateTime(f) : null, ToOn is { } t ? DateOnly.FromDateTime(t) : null, Version);
    }

    private sealed class NoteRow
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public string Text { get; set; } = string.Empty;
        public string WrittenBy { get; set; } = string.Empty;
        public DateTime WrittenAt { get; set; }
        public DateTime? EditedAt { get; set; }
        public bool CanChange { get; set; }

        public ProfessionalNoteData ToData() => new(Id, Text, WrittenBy,
            new DateTimeOffset(DateTime.SpecifyKind(WrittenAt, DateTimeKind.Utc)),
            EditedAt is { } e ? new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc)) : null, CanChange);
    }

    private sealed class LookupRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ContactRow
    {
        public Guid PersonId { get; set; }
        public Guid PersonOrganizationId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    private sealed class ContactsRow
    {
        public int Cases { get; set; }
        public int Referrals { get; set; }
        public int Activities { get; set; }
        public DateTime? First { get; set; }
        public DateTime? Last { get; set; }
    }
}
