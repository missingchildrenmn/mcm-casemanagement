using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class PublicityDal(DbSessionFactory sessions) : IPublicityDal
{
    /// <summary>A Director who may manage the case: not one who takes part in it (TEAM-11).</summary>
    private const string ManagesSql = "mcm.user_has_role(@userId, 'director') AND mcm.can_see_case(@userId, @caseId) AND NOT mcm.is_case_participant(@userId, @caseId)";

    private const string FileCountSql = "(SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'publicity' AND l.team_record_id = p.id)::int";

    public async Task<IReadOnlyList<PublicitySummaryData>?> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_case(@userId, @caseId)", new { caseId, userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<SummaryRow>(s.Command($"""
            SELECT p.id AS "Id", pt.name AS "TypeName", cs.name AS "Service", p.where_ran AS "WhereRan",
                   p.started_on AS "StartedOn", p.ended_on AS "EndedOn", a.display_name AS "ApprovedBy", p.approved_at AS "ApprovedAt",
                   {FileCountSql} AS "FileCount",
                   (SELECT t.id FROM mcm.task t WHERE t.publicity_id = p.id AND t.status = 'open' AND mcm.can_see_task(@userId, t.id)
                     ORDER BY t.id LIMIT 1) AS "OpenTakeDownTaskId"
              FROM mcm.publicity p
              JOIN mcm.publicity_type pt ON pt.id = p.type_id
              LEFT JOIN mcm.consent_service cs ON cs.id = pt.consent_service_id
              LEFT JOIN mcm.app_user a ON a.id = p.approved_by
             WHERE p.case_id = @caseId
             ORDER BY p.ended_on IS NOT NULL, p.started_on DESC, p.id DESC
            """, new { caseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new PublicitySummaryData(r.Id, r.TypeName, r.Service, r.WhereRan, DateOnly.FromDateTime(r.StartedOn),
            r.EndedOn is { } end ? DateOnly.FromDateTime(end) : null, r.ApprovedBy, Utc(r.ApprovedAt), r.FileCount, r.OpenTakeDownTaskId))];
    }

    public async Task<PublicityData?> GetAsync(Guid publicityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<DetailRow>(s.Command($"""
            SELECT p.id AS "Id", p.case_id AS "CaseId", c.number AS "CaseNumber", p.type_id AS "TypeId", p.where_ran AS "WhereRan",
                   p.started_on AS "StartedOn", p.ended_on AS "EndedOn", a.display_name AS "ApprovedBy", p.approved_at AS "ApprovedAt",
                   p.source AS "Source", p.notes AS "Notes", r.display_name AS "RecordedBy", p.created_at AS "RecordedAt",
                   {FileCountSql} AS "FileCount",
                   mcm.can_edit_case(@userId, p.case_id) AS "CanEdit",
                   p.approved_at IS NULL AND p.ended_on IS NULL AND {ManagesSql.Replace("@caseId", "p.case_id", StringComparison.Ordinal)} AS "CanApprove",
                   p.xmin::text::bigint AS "Version"
              FROM mcm.publicity p
              JOIN mcm.case_file c ON c.id = p.case_id
              LEFT JOIN mcm.app_user a ON a.id = p.approved_by
              LEFT JOIN mcm.app_user r ON r.id = p.recorded_by
             WHERE p.id = @publicityId AND mcm.can_see_case(@userId, p.case_id)
            """, new { publicityId, userId = s.UserId }, ct));
        var types = row is null ? null : await TypesAsync(s, row.TypeId, ct);
        IReadOnlyList<MediaRestrictionData> restrictions = row is null ? [] : await RestrictionsAsync(s, row.CaseId, ct);
        await s.CommitAsync(ct);
        return row is null ? null : new PublicityData(row.Id, row.CaseId, row.CaseNumber, row.TypeId, row.WhereRan,
            DateOnly.FromDateTime(row.StartedOn), row.EndedOn is { } end ? DateOnly.FromDateTime(end) : null, row.ApprovedBy,
            Utc(row.ApprovedAt), row.Source, row.Notes, row.RecordedBy, DateTime.SpecifyKind(row.RecordedAt, DateTimeKind.Utc),
            row.FileCount, row.CanEdit, row.CanApprove, row.Version, new PublicityChoicesData(row.CaseNumber, types!, restrictions));
    }

    public async Task<PublicityChoicesData?> GetChoicesAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var number = await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
            "SELECT number FROM mcm.case_file WHERE id = @caseId AND mcm.can_edit_case(@userId, id)", new { caseId, userId = s.UserId }, ct));
        var choices = number is null ? null : new PublicityChoicesData(number, await TypesAsync(s, null, ct), await RestrictionsAsync(s, caseId, ct));
        await s.CommitAsync(ct);
        return choices;
    }

    public async Task<(Guid Id, long Version)> AddAsync(PublicityUpdate publicity, CancellationToken ct = default)
    {
        var clean = Check(publicity);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, clean.CaseId, ct);
        await CheckRunningAsync(s, clean, ct);
        await CheckTypeAsync(s, clean, null, ct);
        var row = await s.Connection.QuerySingleAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.publicity (case_id, type_id, where_ran, started_on, ended_on, source, notes, recorded_by)
            VALUES (@CaseId, @TypeId, @WhereRan, @StartedOn::date, @EndedOn::date, @Source, @Notes, @userId)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(clean, s.UserId), ct));
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(PublicityUpdate publicity, CancellationToken ct = default)
    {
        var clean = Check(publicity);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, clean.CaseId, ct);
        var stored = await s.Connection.QuerySingleOrDefaultAsync<StoredRow>(s.Command(
            "SELECT type_id AS \"TypeId\", ended_on IS NOT NULL AS \"Ended\" FROM mcm.publicity WHERE id = @Id AND case_id = @CaseId",
            clean, ct))
            ?? throw new RecordNotFoundException("That publicity record isn't on this case.");
        // Started again: as a new record, it needs an open case and, for its type, consent.
        var restarted = stored.Ended && clean.EndedOn is null;
        if (restarted)
            await CheckRunningAsync(s, clean, ct);
        await CheckTypeAsync(s, clean, restarted ? null : stored.TypeId, ct);
        // Approval was for this kind of publicity and this run: a different type, or running it
        // again, needs approving again.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.publicity
               SET approved_by = CASE WHEN type_id = @TypeId AND NOT @restarted THEN approved_by END,
                   approved_at = CASE WHEN type_id = @TypeId AND NOT @restarted THEN approved_at END,
                   type_id = @TypeId, where_ran = @WhereRan, started_on = @StartedOn::date, ended_on = @EndedOn::date,
                   source = @Source, notes = @Notes
             WHERE id = @Id AND case_id = @CaseId AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Args(clean, s.UserId, restarted), ct))
            ?? throw new ConcurrencyException("Someone else saved this publicity record after you opened it. Reload to see their changes, then make yours again.");
        // Ended by hand: a take-down task still open for it is done with (CASE-30).
        if (clean.EndedOn is not null)
            await CloseTakeDownTasksAsync(s, clean.Id, ct);
        await s.CommitAsync(ct);
        return version;
    }

    public async Task ApproveAsync(Guid caseId, Guid publicityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {ManagesSql}", new { caseId, userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only a Director who may manage the case approves publicity.");
        var row = await s.Connection.QuerySingleOrDefaultAsync<ApproveRow>(s.Command("""
            SELECT p.approved_at IS NOT NULL AS "Approved", p.ended_on IS NOT NULL AS "Ended",
                   cs.id AS "ServiceId", cs.name AS "Service"
              FROM mcm.publicity p
              JOIN mcm.publicity_type pt ON pt.id = p.type_id
              LEFT JOIN mcm.consent_service cs ON cs.id = pt.consent_service_id AND NOT cs.retired
             WHERE p.id = @publicityId AND p.case_id = @caseId
               FOR UPDATE OF p
            """, new { publicityId, caseId }, ct))
            ?? throw new RecordNotFoundException("That publicity record isn't on this case.");
        if (row.Approved)
            throw new ChangeRefusedException("It has already been approved.");
        if (row.Ended)
            throw new ChangeRefusedException("It has ended, so it isn't approved now.");
        if (row.ServiceId is { } service && !await ConsentChecks.CoveredAsync(s, caseId, service, ct))
            throw new ChangeRefusedException(NoConsent(row.Service!));
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.publicity SET approved_by = @userId, approved_at = now() WHERE id = @publicityId",
            new { publicityId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
    }

    /// <summary>
    /// Completing a take-down task records the end date (CASE-30), when the user may change the
    /// case; used by the task data class only as the task moves from open to done.
    /// </summary>
    internal static Task EndFromTaskAsync(DbSession s, Guid taskId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.publicity p
               SET ended_on = greatest(p.started_on, (now() AT TIME ZONE 'America/Chicago')::date)
              FROM mcm.task t
             WHERE t.id = @taskId AND t.publicity_id = p.id AND t.status = 'done' AND p.ended_on IS NULL
               AND mcm.can_edit_case(@userId, p.case_id)
            """, new { taskId, userId = s.UserId }, ct));

    // --- Helpers ---

    private static Task CloseTakeDownTasksAsync(DbSession s, Guid publicityId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.task SET status = 'done', completed_at = now(), completed_by = @userId,
                                completion_note = 'Ended on the publicity record.'
             WHERE publicity_id = @publicityId AND status = 'open'
            """, new { publicityId, userId = s.UserId }, ct));

    /// <summary>
    /// Running publicity is recorded only on an open case: a closed one's was taken down when it
    /// closed (CASE-30). The case row is held so closing waits for this record, and then sees it.
    /// </summary>
    private static async Task CheckRunningAsync(DbSession s, PublicityUpdate p, CancellationToken ct)
    {
        var status = await s.Connection.ExecuteScalarAsync<string>(s.Command(
            "SELECT status FROM mcm.case_file WHERE id = @CaseId FOR SHARE", p, ct));
        if (p.EndedOn is null && status != "open")
            throw new ChangeRefusedException("The case is closed, so publicity on it has ended: give the date it ended.");
    }

    private static string NoConsent(string service)
        => $"No signed and validated consent form covering {service.ToLowerInvariant()} is on file for this case (CASE-28).";

    /// <summary>
    /// The type is one still offered (or the record's own), shared public information gives its
    /// source (CASE-29), and a type needing consent has a current form covering it (CASE-28): checked
    /// when the record is made and when its type changes.
    /// </summary>
    private static async Task CheckTypeAsync(DbSession s, PublicityUpdate p, Guid? storedType, CancellationToken ct)
    {
        var type = await s.Connection.QuerySingleOrDefaultAsync<TypeRow>(s.Command("""
            SELECT pt.retired AS "Retired", pt.is_public_information AS "IsPublicInformation",
                   cs.id AS "ServiceId", cs.name AS "Service"
              FROM mcm.publicity_type pt
              LEFT JOIN mcm.consent_service cs ON cs.id = pt.consent_service_id AND NOT cs.retired
             WHERE pt.id = @TypeId
            """, p, ct))
            ?? throw new ChangeRefusedException("Choose the kind of publicity from the list.");
        if (type.Retired && storedType != p.TypeId)
            throw new ChangeRefusedException("Choose the kind of publicity from the list.");
        if (type.IsPublicInformation && p.Source is null)
            throw new ChangeRefusedException("Give the source of the public information: a link or where the copy came from (CASE-29).");
        if (storedType != p.TypeId && type.ServiceId is { } service && !await ConsentChecks.CoveredAsync(s, p.CaseId, service, ct))
            throw new ChangeRefusedException(NoConsent(type.Service!));
    }

    private static async Task<IReadOnlyList<MediaRestrictionData>> RestrictionsAsync(DbSession s, Guid caseId, CancellationToken ct)
        => [.. await s.Connection.QueryAsync<MediaRestrictionData>(s.Command("""
            SELECT k.subject_person_id AS "PersonId",
                   -- With several subjects, whose restriction it is.
                   CASE WHEN (SELECT count(DISTINCT cp.person_id) FROM mcm.case_participant cp
                               WHERE cp.case_id = @caseId AND cp.role = 'subject') > 1
                        THEN concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) || ': ' ELSE '' END
                   || k.media_restrictions AS "Text"
              FROM mcm.consent k JOIN mcm.person p ON p.id = k.subject_person_id
             WHERE k.case_id = @caseId AND k.withdrawn_at IS NULL AND k.media_restrictions IS NOT NULL
             ORDER BY k.signed_on, k.id
            """, new { caseId }, ct))];

    private static async Task<IReadOnlyList<PublicityTypeChoice>> TypesAsync(DbSession s, Guid? keep, CancellationToken ct)
        => [.. await s.Connection.QueryAsync<PublicityTypeChoice>(s.Command("""
            SELECT pt.id AS "Id", pt.name AS "Name", cs.name AS "Service", pt.is_public_information AS "IsPublicInformation",
                   pt.retired AS "Retired"
              FROM mcm.publicity_type pt
              LEFT JOIN mcm.consent_service cs ON cs.id = pt.consent_service_id AND NOT cs.retired
             WHERE NOT pt.retired OR pt.id = @keep
             ORDER BY pt.sort_order, pt.name
            """, new { keep }, ct))];

    private static PublicityUpdate Check(PublicityUpdate p)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (p.EndedOn is { } end && end < p.StartedOn)
            throw new ChangeRefusedException("The end date can't be before the start date.");
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        if (p.StartedOn > today)
            throw new ChangeRefusedException("The start date can't be in the future.");
        // An end date is when it was taken down: a planned one would count it as ended already.
        if (p.EndedOn > today)
            throw new ChangeRefusedException("The end date can't be in the future: record it once it has been taken down.");
        return p with { WhereRan = Trim(p.WhereRan), Source = Trim(p.Source), Notes = Trim(p.Notes) };
    }

    private static async Task EnsureCanEditAsync(DbSession s, Guid caseId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_case(@userId, @caseId)", new { userId = s.UserId, caseId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
    }

    private static DynamicParameters Args(PublicityUpdate p, Guid? userId, bool restarted = false)
    {
        var args = new DynamicParameters(new
        {
            p.Id,
            p.CaseId,
            p.TypeId,
            p.WhereRan,
            StartedOn = p.StartedOn.ToDateTime(TimeOnly.MinValue),
            EndedOn = p.EndedOn?.ToDateTime(TimeOnly.MinValue),
            p.Source,
            p.Notes,
            p.Version,
        });
        args.Add("userId", userId);
        args.Add("restarted", restarted);
        return args;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed class SummaryRow
    {
        public Guid Id { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string? Service { get; set; }
        public string? WhereRan { get; set; }
        public DateTime StartedOn { get; set; }
        public DateTime? EndedOn { get; set; }
        public string? ApprovedBy { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public int FileCount { get; set; }
        public Guid? OpenTakeDownTaskId { get; set; }
    }

    private sealed class DetailRow
    {
        public Guid Id { get; set; }
        public Guid CaseId { get; set; }
        public string CaseNumber { get; set; } = string.Empty;
        public Guid TypeId { get; set; }
        public string? WhereRan { get; set; }
        public DateTime StartedOn { get; set; }
        public DateTime? EndedOn { get; set; }
        public string? ApprovedBy { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public string? Source { get; set; }
        public string? Notes { get; set; }
        public string? RecordedBy { get; set; }
        public DateTime RecordedAt { get; set; }
        public int FileCount { get; set; }
        public bool CanEdit { get; set; }
        public bool CanApprove { get; set; }
        public long Version { get; set; }
    }

    private sealed class StoredRow
    {
        public Guid TypeId { get; set; }
        public bool Ended { get; set; }
    }

    private sealed class TypeRow
    {
        public bool Retired { get; set; }
        public bool IsPublicInformation { get; set; }
        public Guid? ServiceId { get; set; }
        public string? Service { get; set; }
    }

    private sealed class ApproveRow
    {
        public bool Approved { get; set; }
        public bool Ended { get; set; }
        public Guid? ServiceId { get; set; }
        public string? Service { get; set; }
    }

    private sealed class IdVersionRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }
}
