using System.Globalization;
using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Volunteer hours (VOL-1 to VOL-5). Access is mcm.can_see_time.</summary>
public sealed class TimeDal(DbSessionFactory sessions) : ITimeDal
{
    private const string SelectSql = """
        SELECT e.id AS "Id", e.person_id AS "PersonId",
               coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "PersonName",
               e.worked_on AS "WorkedOn", e.period_end AS "PeriodEnd", e.hours AS "Hours",
               e.time_type_id AS "TimeTypeId", t.name AS "TimeTypeName",
               e.case_id AS "CaseId", c.number AS "CaseNumber", e.activity_id AS "ActivityId", e.note AS "Note",
               u.display_name AS "EnteredByName",
               mcm.can_see_time(@userId, e.person_id) AS "CanEdit",
               e.xmin::text::bigint AS "Version"
          FROM mcm.time_entry e
          JOIN mcm.person p ON p.id = e.person_id
          JOIN mcm.time_type t ON t.id = e.time_type_id
          LEFT JOIN mcm.case_file c ON c.id = e.case_id
          LEFT JOIN mcm.app_user u ON u.id = e.entered_by
        """;

    // Who may enter hours for a person: themselves, or a Director for anyone who is or was on the team.
    private const string CanEnterSql = """
        SELECT EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
               AND (EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id = @personId)
                    OR (mcm.user_has_role(@userId, 'director') AND mcm.is_team_person(@personId)))
        """;

    public async Task<TimeLogContextData?> GetLogContextAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ContextRow>(s.Command("""
            SELECT u.person_id AS "PersonId",
                   (SELECT e.time_type_id FROM mcm.time_entry e JOIN mcm.time_type t ON t.id = e.time_type_id
                     WHERE e.person_id = u.person_id AND e.entered_by = u.id AND NOT t.retired
                     ORDER BY e.created_at DESC LIMIT 1) AS "LastTypeId",
                   coalesce((SELECT sum(e.hours) FROM mcm.time_entry e
                              WHERE e.person_id = u.person_id
                                AND extract(year FROM e.worked_on) = extract(year FROM mcm.local_today())), 0) AS "YearHours"
              FROM mcm.app_user u
             WHERE u.id = @userId AND u.person_id IS NOT NULL
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new TimeLogContextData(row.PersonId, row.LastTypeId, row.YearHours);
    }

    public async Task<TimeEntryListData?> ListAsync(Guid personId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var head = await s.Connection.QuerySingleOrDefaultAsync<(string Name, bool CanEnter)>(s.Command($"""
            SELECT coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)'),
                   ({CanEnterSql})
              FROM mcm.person p
             WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_see_time(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        if (head.Name is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        // An entry over a period counts in the period it starts in.
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            {SelectSql}
             WHERE e.person_id = @personId AND e.worked_on BETWEEN @from::date AND @to::date
             ORDER BY e.worked_on DESC, e.created_at DESC
            """, new { personId, userId = s.UserId, from = Date(from), to = Date(to) }, ct));
        await s.CommitAsync(ct);
        return new TimeEntryListData(personId, head.Name, head.CanEnter, [.. rows.Select(r => r.ToData())]);
    }

    public async Task<TimeEntryData?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command($"""
            {SelectSql}
             WHERE e.id = @id AND mcm.can_see_time(@userId, e.person_id)
            """, new { id, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<bool> CanEnterAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var may = await s.Connection.ExecuteScalarAsync<bool>(s.Command(CanEnterSql, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return may;
    }

    public async Task<(Guid Id, long Version)> AddAsync(TimeEntryUpdate entry, CancellationToken ct = default)
    {
        Check(entry);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(CanEnterSql, new { personId = entry.PersonId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't enter hours for this person.");
        await CheckChoicesAsync(s, entry, ct);
        (Guid Id, long Version) row;
        try
        {
            row = await s.Connection.QuerySingleAsync<(Guid, long)>(s.Command("""
                INSERT INTO mcm.time_entry (person_id, worked_on, period_end, hours, time_type_id, case_id, activity_id, note, entered_by)
                VALUES (@PersonId, @WorkedOn::date, @PeriodEnd::date, @Hours, @TimeTypeId, @CaseId, @ActivityId, @Note, @userId)
                RETURNING id, xmin::text::bigint
                """, Args(entry, s.UserId), ct));
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException("The hours from this activity are already logged.");
        }
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(TimeEntryUpdate entry, CancellationToken ct = default)
    {
        Check(entry);
        await using var s = await sessions.BeginAsync(ct);
        // Whether the user may change it first, so the choices' checks tell nobody else anything.
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.time_entry WHERE id = @Id AND person_id = @PersonId AND mcm.can_see_time(@userId, person_id))",
                new { entry.Id, entry.PersonId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("This entry doesn't exist, or you can't change it.");
        await CheckChoicesAsync(s, entry, ct);
        // The person and the activity an entry came from don't change.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.time_entry
               SET worked_on = @WorkedOn::date, period_end = @PeriodEnd::date, hours = @Hours, time_type_id = @TimeTypeId,
                   case_id = @CaseId, note = @Note
             WHERE id = @Id AND person_id = @PersonId AND xmin::text::bigint = @Version AND mcm.can_see_time(@userId, person_id)
            RETURNING xmin::text::bigint
            """, Args(entry, s.UserId), ct));
        if (version is null)
        {
            throw await CanTouchAsync(s, entry.Id, ct)
                ? new ConcurrencyException("Someone else saved this entry after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This entry doesn't exist, or you can't change it.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task DeleteAsync(Guid id, long version, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (await s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.time_entry WHERE id = @id AND xmin::text::bigint = @version AND mcm.can_see_time(@userId, person_id)",
                new { id, version, userId = s.UserId }, ct)) == 0)
        {
            throw await CanTouchAsync(s, id, ct)
                ? new ConcurrencyException("Someone else changed this entry after you opened it. Reload it, then decide again.")
                : new RecordNotFoundException("This entry doesn't exist, or you can't remove it.");
        }
        await s.CommitAsync(ct);
    }

    private static Task<bool> CanTouchAsync(DbSession s, Guid id, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.time_entry WHERE id = @id AND mcm.can_see_time(@userId, person_id))",
            new { id, userId = s.UserId }, ct));

    public async Task<ActivityTimeOfferData?> GetActivityOfferAsync(Guid activityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<OfferRow>(s.Command("""
            SELECT a.duration_minutes AS "Minutes", (a.occurred_at AT TIME ZONE 'America/Chicago')::date AS "On",
                   CASE WHEN EXISTS (SELECT 1 FROM mcm.case_assignment x WHERE x.case_id = a.case_id AND x.user_id = u.id) THEN a.case_id END AS "CaseId"
              FROM mcm.activity a JOIN mcm.app_user u ON u.id = a.recorded_by
             WHERE a.id = @activityId AND u.id = @userId AND u.person_id IS NOT NULL AND a.duration_minutes > 0
               AND NOT EXISTS (SELECT 1 FROM mcm.time_entry e WHERE e.activity_id = a.id)
            """, new { activityId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        // At most a day's hours: an activity longer than that is logged by hand.
        return row is null ? null : new ActivityTimeOfferData(Math.Min(24m, Math.Round(row.Minutes / 60m, 2)), DateOnly.FromDateTime(row.On), row.CaseId);
    }

    private sealed class OfferRow
    {
        public int Minutes { get; set; }
        public DateTime On { get; set; }
        public Guid? CaseId { get; set; }
    }

    public async Task<HoursReportData?> GetReportAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var allowed = await s.Connection.QuerySingleAsync<(bool Allowed, string? Value)>(s.Command(
            "SELECT mcm.user_has_role(@userId, 'director'), (SELECT value FROM mcm.setting WHERE name = 'volunteer_hour_value')",
            new { userId = s.UserId }, ct));
        if (!allowed.Allowed)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<ReportRow>(s.Command("""
            SELECT p.id AS "PersonId",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "PersonName",
                   t.name AS "TypeName", sum(e.hours) AS "Hours", count(*)::int AS "Entries"
              FROM mcm.time_entry e
              JOIN mcm.person p ON p.id = e.person_id
              JOIN mcm.time_type t ON t.id = e.time_type_id
             WHERE e.worked_on BETWEEN @from::date AND @to::date
             GROUP BY p.id, p.given_name, p.family_name, t.name
             ORDER BY 2, 1, 3
            """, new { from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue) }, ct));
        await s.CommitAsync(ct);
        return new HoursReportData(SettingsDal.HourValue(allowed.Value),
            [.. rows.Select(r => new HoursReportRow(r.PersonId, r.PersonName, r.TypeName, r.Hours, r.Entries))]);
    }

    private sealed class ReportRow
    {
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public decimal Hours { get; set; }
        public int Entries { get; set; }
    }

    public async Task<IReadOnlyList<LookupData>> ListTeamAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   NULL AS "Code"
              FROM mcm.person p
             WHERE mcm.user_has_role(@userId, 'director') AND p.merged_into IS NULL AND mcm.is_team_person(p.id)
             ORDER BY 2
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListTypesAsync(Guid? keep, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT id AS "Id", name AS "Name", NULL AS "Code" FROM mcm.time_type
             WHERE NOT retired OR id = @keep ORDER BY sort_order, name
            """, new { keep }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListCasesAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT DISTINCT c.id AS "Id", c.number AS "Name", NULL AS "Code"
              FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id AND u.person_id = @personId
              JOIN mcm.case_file c ON c.id = a.case_id
             WHERE mcm.can_see_time(@userId, @personId)
             ORDER BY 2 DESC
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static async Task CheckChoicesAsync(DbSession s, TimeEntryUpdate e, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.time_type t WHERE t.id = @TimeTypeId
                                AND (NOT t.retired OR EXISTS (SELECT 1 FROM mcm.time_entry x WHERE x.id = @Id AND x.time_type_id = t.id)))
                """, new { e.TimeTypeId, e.Id }, ct)))
            throw new ChangeRefusedException("Choose the kind of time.");
        if (e.CaseId is { } caseId && !await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                                WHERE a.case_id = @caseId AND u.person_id = @PersonId)
                    OR EXISTS (SELECT 1 FROM mcm.time_entry x WHERE x.id = @Id AND x.case_id = @caseId)
                """, new { caseId, e.PersonId, e.Id }, ct)))
            throw new ChangeRefusedException("Choose one of the person's own cases, or none.");
    }

    private static void Check(TimeEntryUpdate e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Hours <= 0)
            throw new ChangeRefusedException("Enter the hours, more than 0.");
        if (e.Hours > TimeLimits.MaxHours)
            throw new ChangeRefusedException($"At most {TimeLimits.MaxHours:0} hours in one entry.");
        if (e.PeriodEnd is { } end && end <= e.WorkedOn)
            throw new ChangeRefusedException("A period ends after the day it starts.");
        var days = (e.PeriodEnd ?? e.WorkedOn).DayNumber - e.WorkedOn.DayNumber + 1;
        if (e.Hours > 24m * days)
            throw new ChangeRefusedException(days == 1 ? "A day has 24 hours." : $"That period has {24 * days} hours at most.");
        if (e.Note?.Length > TimeLimits.Note)
            throw new ChangeRefusedException("The note is too long.");
    }

    private static object Args(TimeEntryUpdate e, Guid? userId) => new
    {
        e.Id,
        e.PersonId,
        WorkedOn = Date(e.WorkedOn),
        PeriodEnd = e.PeriodEnd is { } p ? Date(p) : null,
        e.Hours,
        e.TimeTypeId,
        e.CaseId,
        e.ActivityId,
        Note = string.IsNullOrWhiteSpace(e.Note) ? null : e.Note.Trim(),
        e.Version,
        userId,
    };

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class ContextRow
    {
        public Guid PersonId { get; set; }
        public Guid? LastTypeId { get; set; }
        public decimal YearHours { get; set; }
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public DateTime WorkedOn { get; set; }
        public DateTime? PeriodEnd { get; set; }
        public decimal Hours { get; set; }
        public Guid TimeTypeId { get; set; }
        public string TimeTypeName { get; set; } = string.Empty;
        public Guid? CaseId { get; set; }
        public string? CaseNumber { get; set; }
        public Guid? ActivityId { get; set; }
        public string? Note { get; set; }
        public string? EnteredByName { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }

        public TimeEntryData ToData() => new(Id, PersonId, PersonName, DateOnly.FromDateTime(WorkedOn),
            PeriodEnd is { } p ? DateOnly.FromDateTime(p) : null, Hours, TimeTypeId, TimeTypeName, CaseId, CaseNumber,
            ActivityId, Note, EnteredByName, CanEdit, Version);
    }
}
