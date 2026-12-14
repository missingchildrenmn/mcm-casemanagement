using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Outside records on a PEP's file (PEP-3, PEP-4, PEP-14). Access is mcm.can_see_pep_record / can_edit_pep_record.</summary>
public sealed class PepRecordDal(DbSessionFactory sessions) : IPepRecordDal
{
    private const string SelectSql = """
        SELECT r.id AS "Id", r.person_id AS "PersonId",
               coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "PersonName",
               r.kind AS "Kind", r.record_date AS "RecordDate", r.jurisdiction AS "Jurisdiction", r.record_number AS "RecordNumber",
               r.description AS "Description", r.legal_status AS "LegalStatus", r.matched_on AS "MatchedOn",
               r.match_confidence AS "MatchConfidence", r.source AS "Source", r.visibility AS "Visibility",
               u.display_name AS "RecordedByName", r.recorded_at AS "RecordedAt",
               (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'pep_record' AND l.team_record_id = r.id)::int AS "FileCount",
               mcm.can_edit_pep_record(@userId, r.id) AS "CanEdit",
               r.xmin::text::bigint AS "Version"
          FROM mcm.pep_record r
          JOIN mcm.person p ON p.id = r.person_id
          LEFT JOIN mcm.app_user u ON u.id = r.recorded_by
        """;

    public async Task<IReadOnlyList<PepRecordData>?> ListAsync(Guid personId, CancellationToken ct = default)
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
             WHERE r.person_id = @personId AND mcm.can_see_pep_record(@userId, r.id)
             ORDER BY r.record_date DESC NULLS LAST, r.recorded_at DESC
            """, new { personId, userId = s.UserId }, ct))).ToList();
        var people = await PeopleAsync(s, [.. rows.Select(r => r.Id)], ct);
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData(people[r.Id]))];
    }

    public async Task<PepRecordData?> GetAsync(Guid recordId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command($"""
            {SelectSql}
             WHERE r.id = @recordId AND mcm.can_see_pep_record(@userId, r.id)
            """, new { recordId, userId = s.UserId }, ct));
        var people = row is null ? null : await PeopleAsync(s, [row.Id], ct);
        await s.CommitAsync(ct);
        return row?.ToData(people![row.Id]);
    }

    public async Task<bool> CanAddAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var may = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @personId)",
            new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return may;
    }

    public async Task<(Guid Id, long Version)> AddAsync(PepRecordUpdate record, CancellationToken ct = default)
    {
        Check(record);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @PersonId)",
                new { record.PersonId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("There is no file for this person that you can add to.");
        var row = await s.Connection.QuerySingleAsync<(Guid Id, long Version)>(s.Command("""
            INSERT INTO mcm.pep_record (person_id, kind, record_date, jurisdiction, record_number, description, legal_status,
                                        matched_on, match_confidence, source, visibility, recorded_by)
            VALUES (@PersonId, @Kind, @RecordDate::date, @Jurisdiction, @RecordNumber, @Description, @LegalStatus,
                    @MatchedOn, @MatchConfidence, @Source, @Visibility, @userId)
            RETURNING id, xmin::text::bigint
            """, Args(record, s.UserId), ct));
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(PepRecordUpdate record, CancellationToken ct = default)
    {
        Check(record);
        await using var s = await sessions.BeginAsync(ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.pep_record
               SET kind = @Kind, record_date = @RecordDate::date, jurisdiction = @Jurisdiction, record_number = @RecordNumber,
                   description = @Description, legal_status = @LegalStatus, matched_on = @MatchedOn,
                   match_confidence = @MatchConfidence, source = @Source, visibility = @Visibility
             WHERE id = @Id AND person_id = @PersonId AND xmin::text::bigint = @Version AND mcm.can_edit_pep_record(@userId, id)
            RETURNING xmin::text::bigint
            """, Args(record, s.UserId), ct));
        if (version is null)
        {
            var editable = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_pep_record(@userId, @Id)", new { userId = s.UserId, record.Id }, ct));
            throw editable
                ? new ConcurrencyException("Someone else saved this record after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This record doesn't exist, or you can't change it.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<Guid> AddPersonAsync(Guid recordId, Guid? personId, string? name, string? role, CancellationToken ct = default)
    {
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        role = string.IsNullOrWhiteSpace(role) ? null : role.Trim();
        if ((personId is null) == (name is null))
            throw new ChangeRefusedException("Choose a person, or type a name for someone not in MCM's records.");
        if (name?.Length > 200 || role?.Length > 200)
            throw new ChangeRefusedException("That is too long.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureEditableAsync(s, recordId, ct);
        if (personId is { } p && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @p AND merged_into IS NULL AND mcm.can_see_person(@userId, id))",
                new { p, userId = s.UserId }, ct)))
            throw new ChangeRefusedException("That person doesn't exist, or you can't see them.");
        if (personId is { } self && await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.pep_record WHERE id = @recordId AND person_id = @self)", new { recordId, self }, ct)))
            throw new ChangeRefusedException("This is the PEP's own record: add the other people involved.");
        Guid id;
        try
        {
            id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.pep_record_person (pep_record_id, person_id, name, role) VALUES (@recordId, @personId, @name, @role)
                RETURNING id
                """, new { recordId, personId, name, role }, ct));
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException("They are already on this record.");
        }
        if (personId is not null && await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT count(*) > 1 FROM mcm.pep_record_person WHERE pep_record_id = @recordId AND person_id = @personId",
                new { recordId, personId }, ct)))
            throw new ChangeRefusedException("They are already on this record.");
        await s.CommitAsync(ct);
        return id;
    }

    public async Task RemovePersonAsync(Guid recordId, Guid involvedId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureEditableAsync(s, recordId, ct);
        var removed = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.pep_record_person WHERE id = @involvedId AND pep_record_id = @recordId", new { involvedId, recordId }, ct));
        if (removed == 0)
            throw new RecordNotFoundException("That person isn't on this record.");
        await s.CommitAsync(ct);
    }

    private static async Task EnsureEditableAsync(DbSession s, Guid recordId, CancellationToken ct)
    {
        // Lock the record so its people change one at a time.
        if (await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
                SELECT mcm.can_edit_pep_record(@userId, id) FROM mcm.pep_record WHERE id = @recordId FOR UPDATE
                """, new { recordId, userId = s.UserId }, ct)) != true)
            throw new RecordNotFoundException("This record doesn't exist, or you can't change it.");
    }

    /// <summary>The people involved in each record; a person record's name only for those who may see the person.</summary>
    private static async Task<ILookup<Guid, PepRecordPersonData>> PeopleAsync(DbSession s, Guid[] recordIds, CancellationToken ct)
    {
        var rows = await s.Connection.QueryAsync<PersonRow>(s.Command("""
            SELECT x.pep_record_id AS "RecordId", x.id AS "Id",
                   CASE WHEN x.person_id IS NOT NULL AND mcm.can_see_client_data(@userId, x.person_id) THEN x.person_id END AS "PersonId",
                   CASE WHEN x.person_id IS NULL THEN x.name
                        WHEN mcm.can_see_client_data(@userId, x.person_id)
                        THEN coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')
                        ELSE '(someone whose record you can''t see)' END AS "Name",
                   x.role AS "Role"
              FROM mcm.pep_record_person x
              LEFT JOIN mcm.person p ON p.id = x.person_id
             WHERE x.pep_record_id = ANY(@recordIds)
             ORDER BY x.created_at
            """, new { recordIds, userId = s.UserId }, ct));
        return rows.ToLookup(r => r.RecordId, r => new PepRecordPersonData(r.Id, r.PersonId, r.Name, r.Role));
    }

    private static void Check(PepRecordUpdate r)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (!PepRecordValues.Kinds.Contains(r.Kind))
            throw new ChangeRefusedException("Choose the kind of record.");
        if (string.IsNullOrWhiteSpace(r.Description))
            throw new ChangeRefusedException("Describe the record, factually.");
        if (r.Description.Length > 4000 || r.Jurisdiction?.Length > 200 || r.RecordNumber?.Length > 200)
            throw new ChangeRefusedException("Something is too long.");
        if (PepRecordValues.NeedsLegalStatus(r.Kind) && r.LegalStatus is null)
            throw new ChangeRefusedException("An allegation or a charge always says where it stands: alleged, charged, convicted, dismissed or unknown (PEP-4).");
        if (!PepRecordValues.NeedsLegalStatus(r.Kind) && r.LegalStatus is not null)
            throw new ChangeRefusedException("Only an allegation or a charge has a legal status.");
        if (r.LegalStatus is not null && !PepRecordValues.LegalStatuses.Contains(r.LegalStatus))
            throw new ChangeRefusedException("Choose the legal status.");
        if (r.MatchedOn.Count == 0 || r.MatchedOn.Any(m => !PepRecordValues.MatchedOn.Contains(m)))
            throw new ChangeRefusedException("Say what the record was matched on (PEP-4).");
        if (!PepRecordValues.Confidences.Contains(r.MatchConfidence))
            throw new ChangeRefusedException("Choose how sure the match is (PEP-4).");
        if (!PepRecordValues.Sources.Contains(r.Source))
            throw new ChangeRefusedException("Choose the source.");
        if (r.Visibility is not (PepRecordValues.Shared or PepRecordValues.DirectorsOnly))
            throw new ChangeRefusedException("Choose who sees the record.");
    }

    private static object Args(PepRecordUpdate r, Guid? userId) => new
    {
        r.Id,
        r.PersonId,
        r.Kind,
        RecordDate = r.RecordDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        Jurisdiction = Blank(r.Jurisdiction),
        RecordNumber = Blank(r.RecordNumber),
        Description = r.Description.Trim(),
        r.LegalStatus,
        MatchedOn = r.MatchedOn.ToArray(),
        r.MatchConfidence,
        r.Source,
        r.Visibility,
        r.Version,
        userId,
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public DateTime? RecordDate { get; set; }
        public string? Jurisdiction { get; set; }
        public string? RecordNumber { get; set; }
        public string Description { get; set; } = string.Empty;
        public string? LegalStatus { get; set; }
        public string[] MatchedOn { get; set; } = [];
        public string MatchConfidence { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string Visibility { get; set; } = string.Empty;
        public string? RecordedByName { get; set; }
        public DateTime RecordedAt { get; set; }
        public int FileCount { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }

        public PepRecordData ToData(IEnumerable<PepRecordPersonData> people) => new(Id, PersonId, PersonName, Kind,
            RecordDate is { } d ? DateOnly.FromDateTime(d) : null, Jurisdiction, RecordNumber, Description, LegalStatus, MatchedOn,
            MatchConfidence, Source, Visibility, RecordedByName, new DateTimeOffset(DateTime.SpecifyKind(RecordedAt, DateTimeKind.Utc)),
            [.. people], FileCount, CanEdit, Version);
    }

    private sealed class PersonRow
    {
        public Guid RecordId { get; set; }
        public Guid Id { get; set; }
        public Guid? PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Role { get; set; }
    }
}
