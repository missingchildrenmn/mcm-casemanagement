using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Background findings (BGC-1 to BGC-6). Read with <c>mcm.can_see_case</c> and changed with
/// <c>mcm.can_edit_case</c> on the finding's case; no other query reads the table (BGC-3).
/// </summary>
public sealed class FindingDal(DbSessionFactory sessions) : IFindingDal
{
    private const string FileCountSql = "(SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'finding' AND l.team_record_id = f.id)::int";

    private const string ParentSql = """
        SELECT c.id AS "CaseId", c.number AS "CaseNumber", cp.id AS "ParticipantId",
               coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "ParticipantName",
               cp.role AS "Role"
          FROM mcm.case_participant cp
          JOIN mcm.case_file c ON c.id = cp.case_id
          JOIN mcm.person p ON p.id = cp.person_id
        """;

    public async Task<FindingListData?> ListAsync(Guid caseId, Guid participantId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var parent = await s.Connection.QuerySingleOrDefaultAsync<ParentRow>(s.Command($"""
            {ParentSql}
             WHERE cp.id = @participantId AND cp.case_id = @caseId AND mcm.can_see_case(@userId, c.id)
            """, new { caseId, participantId, userId = s.UserId }, ct));
        if (parent is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var canEdit = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT mcm.can_edit_case(@userId, @caseId)", new { caseId, userId = s.UserId }, ct));
        var rows = await s.Connection.QueryAsync<SummaryRow>(s.Command($"""
            SELECT f.id AS "Id", f.source AS "Source", f.record_type AS "RecordType", f.jurisdiction AS "Jurisdiction",
                   f.record_number AS "RecordNumber", f.record_date AS "RecordDate", f.description AS "Description",
                   f.disposition AS "Disposition", f.matched_on AS "MatchedOn", f.match_confidence AS "MatchConfidence",
                   f.checked_on AS "CheckedOn", u.display_name AS "CheckedByName", {FileCountSql} AS "FileCount"
              FROM mcm.background_finding f
              LEFT JOIN mcm.app_user u ON u.id = f.checked_by
             WHERE f.case_participant_id = @participantId AND f.case_id = @caseId
             ORDER BY f.checked_on DESC, f.id DESC
            """, new { caseId, participantId }, ct));
        await s.CommitAsync(ct);
        return new FindingListData(parent.ToData(), canEdit, [.. rows.Select(r => new FindingSummaryData(r.Id, r.Source, r.RecordType,
            r.Jurisdiction, r.RecordNumber, r.RecordDate is { } d ? DateOnly.FromDateTime(d) : null, r.Description, r.Disposition,
            r.MatchedOn ?? [], r.MatchConfidence, DateOnly.FromDateTime(r.CheckedOn), r.CheckedByName, r.FileCount))]);
    }

    public async Task<FindingData?> GetAsync(Guid findingId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<DetailRow>(s.Command($"""
            SELECT f.id AS "Id", c.id AS "CaseId", c.number AS "CaseNumber", cp.id AS "ParticipantId",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "ParticipantName",
                   cp.role AS "Role",
                   f.source AS "Source", f.record_type AS "RecordType", f.jurisdiction AS "Jurisdiction",
                   f.record_number AS "RecordNumber", f.record_date AS "RecordDate", f.description AS "Description",
                   f.disposition AS "Disposition", f.matched_on AS "MatchedOn", f.match_confidence AS "MatchConfidence",
                   f.checked_by AS "CheckedById", u.display_name AS "CheckedByName", f.checked_on AS "CheckedOn", f.notes AS "Notes",
                   {FileCountSql} AS "FileCount", mcm.can_edit_finding(@userId, f.id) AS "CanEdit", f.xmin::text::bigint AS "Version"
              FROM mcm.background_finding f
              JOIN mcm.case_participant cp ON cp.id = f.case_participant_id
              JOIN mcm.case_file c ON c.id = f.case_id
              JOIN mcm.person p ON p.id = cp.person_id
              LEFT JOIN mcm.app_user u ON u.id = f.checked_by
             WHERE f.id = @findingId AND mcm.can_see_finding(@userId, f.id)
            """, new { findingId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new FindingData(row.Id,
            new FindingParentData(row.CaseId, row.CaseNumber, row.ParticipantId, row.ParticipantName, row.Role),
            row.Source, row.RecordType, row.Jurisdiction, row.RecordNumber, row.RecordDate is { } d ? DateOnly.FromDateTime(d) : null,
            row.Description, row.Disposition, row.MatchedOn ?? [], row.MatchConfidence, row.CheckedById, row.CheckedByName,
            DateOnly.FromDateTime(row.CheckedOn), row.Notes, row.FileCount, row.CanEdit, row.Version);
    }

    public async Task<FindingParentData?> GetParentAsync(Guid caseId, Guid participantId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var parent = await s.Connection.QuerySingleOrDefaultAsync<ParentRow>(s.Command($"""
            {ParentSql}
             WHERE cp.id = @participantId AND cp.case_id = @caseId AND mcm.can_edit_case(@userId, c.id)
            """, new { caseId, participantId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return parent?.ToData();
    }

    public async Task<(Guid Id, long Version)> AddAsync(FindingUpdate finding, CancellationToken ct = default)
    {
        var clean = Check(finding);
        await using var s = await sessions.BeginAsync(ct);
        // Who checked defaults to whoever records it.
        clean = clean with { CheckedById = clean.CheckedById ?? s.UserId };
        await EnsureCanEditAsync(s, clean, ct);
        await CheckCheckerAsync(s, clean, null, ct);
        var row = await s.Connection.QuerySingleAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.background_finding (case_participant_id, case_id, source, record_type, jurisdiction, record_number,
                                                record_date, description, disposition, matched_on, match_confidence,
                                                checked_by, checked_on, notes)
            VALUES (@ParticipantId, @CaseId, @Source, @RecordType, @Jurisdiction, @RecordNumber,
                    @RecordDate::date, @Description, @Disposition, @MatchedOn, @MatchConfidence,
                    @CheckedById, @CheckedOn::date, @Notes)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(clean), ct));
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(FindingUpdate finding, CancellationToken ct = default)
    {
        var clean = Check(finding);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, clean, ct);
        await CheckCheckerAsync(s, clean, clean.Id, ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.background_finding
               SET source = @Source, record_type = @RecordType, jurisdiction = @Jurisdiction, record_number = @RecordNumber,
                   record_date = @RecordDate::date, description = @Description, disposition = @Disposition,
                   matched_on = @MatchedOn, match_confidence = @MatchConfidence, checked_by = @CheckedById,
                   checked_on = @CheckedOn::date, notes = @Notes
             WHERE id = @Id AND case_participant_id = @ParticipantId AND case_id = @CaseId AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Args(clean), ct));
        if (version is null)
        {
            var exists = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.background_finding WHERE id = @Id AND case_participant_id = @ParticipantId)", clean, ct));
            throw exists
                ? new ConcurrencyException("Someone else saved this finding after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("That finding isn't on this person's part in the case.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    /// <summary>
    /// The participation is on the case, and the user may change the case. Locks the participation
    /// so it can't be taken off the case while the finding is saved.
    /// </summary>
    private static async Task EnsureCanEditAsync(DbSession s, FindingUpdate f, CancellationToken ct)
    {
        if (await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
                SELECT true FROM mcm.case_participant cp
                 WHERE cp.id = @ParticipantId AND cp.case_id = @CaseId AND mcm.can_edit_case(@userId, cp.case_id)
                   FOR SHARE OF cp
                """, new { f.ParticipantId, f.CaseId, userId = s.UserId }, ct)) is null)
            throw new RecordNotFoundException("That person isn't on this case, or you can't change the case.");
    }

    /// <summary>Who checked is an active case worker or Director (or the finding's own, kept as it was).</summary>
    private static async Task CheckCheckerAsync(DbSession s, FindingUpdate f, Guid? findingId, CancellationToken ct)
    {
        if (f.CheckedById is not { } checker)
            throw new ChangeRefusedException("Choose who checked (BGC-1).");
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE id = @checker AND status = 'active'
                                  AND (mcm.user_has_role(id, 'case_worker') OR mcm.user_has_role(id, 'director')))
                    OR EXISTS (SELECT 1 FROM mcm.background_finding WHERE id = @findingId AND checked_by = @checker)
                """, new { checker, findingId }, ct)))
            throw new ChangeRefusedException("Choose who checked from the list.");
    }

    public async Task<IReadOnlyList<LookupData>> ListCheckersAsync(Guid? current, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT u.id AS "Id", u.display_name AS "Name", NULL::text AS "Code"
              FROM mcm.app_user u
             WHERE (u.status = 'active' AND (mcm.user_has_role(u.id, 'case_worker') OR mcm.user_has_role(u.id, 'director')))
                OR u.id = @current
             ORDER BY u.display_name
            """, new { current }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static FindingUpdate Check(FindingUpdate f)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (string.IsNullOrWhiteSpace(f.Source))
            throw new ChangeRefusedException("Give the source of the record, for example state court records.");
        if (f.Source.Trim().Length > 200 || f.Jurisdiction?.Trim().Length > 200 || f.RecordNumber?.Trim().Length > 200
            || f.Description?.Trim().Length > 4000 || f.Notes?.Trim().Length > 4000 || f.Disposition?.Trim().Length > 1000)
            throw new ChangeRefusedException("Some of the text is too long.");
        if (!FindingValues.RecordTypes.Contains(f.RecordType))
            throw new ChangeRefusedException("Choose the kind of record.");
        if (f.MatchedOn.Count == 0 || f.MatchedOn.Any(m => !FindingValues.MatchedOn.Contains(m)))
            throw new ChangeRefusedException("Say what the record was matched on (BGC-2).");
        if (!FindingValues.Confidence.Contains(f.MatchConfidence))
            throw new ChangeRefusedException("Choose how sure the match is (BGC-2).");
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        if (f.CheckedOn > today || f.RecordDate > today)
            throw new ChangeRefusedException("A date can't be in the future.");
        return f with
        {
            Source = f.Source.Trim(),
            Jurisdiction = Trim(f.Jurisdiction),
            RecordNumber = Trim(f.RecordNumber),
            Description = Trim(f.Description),
            Disposition = Trim(f.Disposition),
            Notes = Trim(f.Notes),
            MatchedOn = [.. f.MatchedOn.Distinct(StringComparer.Ordinal)],
        };
    }

    private static DynamicParameters Args(FindingUpdate f)
        => new(new
        {
            f.Id,
            f.CaseId,
            f.ParticipantId,
            f.Source,
            f.RecordType,
            f.Jurisdiction,
            f.RecordNumber,
            RecordDate = f.RecordDate?.ToDateTime(TimeOnly.MinValue),
            f.Description,
            f.Disposition,
            MatchedOn = f.MatchedOn.ToArray(),
            f.MatchConfidence,
            f.CheckedById,
            CheckedOn = f.CheckedOn.ToDateTime(TimeOnly.MinValue),
            f.Notes,
            f.Version,
        });

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class ParentRow
    {
        public Guid CaseId { get; set; }
        public string CaseNumber { get; set; } = string.Empty;
        public Guid ParticipantId { get; set; }
        public string ParticipantName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;

        public FindingParentData ToData() => new(CaseId, CaseNumber, ParticipantId, ParticipantName, Role);
    }

    private sealed class SummaryRow
    {
        public Guid Id { get; set; }
        public string Source { get; set; } = string.Empty;
        public string RecordType { get; set; } = string.Empty;
        public string? Jurisdiction { get; set; }
        public string? RecordNumber { get; set; }
        public DateTime? RecordDate { get; set; }
        public string? Description { get; set; }
        public string? Disposition { get; set; }
        public string[]? MatchedOn { get; set; }
        public string MatchConfidence { get; set; } = string.Empty;
        public DateTime CheckedOn { get; set; }
        public string? CheckedByName { get; set; }
        public int FileCount { get; set; }
    }

    private sealed class DetailRow
    {
        public Guid Id { get; set; }
        public Guid CaseId { get; set; }
        public string CaseNumber { get; set; } = string.Empty;
        public Guid ParticipantId { get; set; }
        public string ParticipantName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string RecordType { get; set; } = string.Empty;
        public string? Jurisdiction { get; set; }
        public string? RecordNumber { get; set; }
        public DateTime? RecordDate { get; set; }
        public string? Description { get; set; }
        public string? Disposition { get; set; }
        public string[]? MatchedOn { get; set; }
        public string MatchConfidence { get; set; } = string.Empty;
        public Guid? CheckedById { get; set; }
        public string? CheckedByName { get; set; }
        public DateTime CheckedOn { get; set; }
        public string? Notes { get; set; }
        public int FileCount { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }
    }

    private sealed class IdVersionRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }
}
