using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class MemberDal(DbSessionFactory sessions) : IMemberDal
{
    /// <summary>A Director, not about themselves (TEAM-11), and the person is or was on the team.</summary>
    private const string CanEditSql = """
        mcm.user_has_role(@userId, 'director')
        AND @personId IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
        AND mcm.is_team_person(@personId)
        """;

    private const string Refusal = "Only a Director can change a team member's incidents and milestones, and not their own.";

    private const string Stale = "Someone else changed these after you opened them. Reload to see their change, then make yours again.";

    public async Task<IReadOnlyList<PersonIncidentData>?> GetIncidentsAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        // Directors only, never their own; members never see theirs (TEAM-27).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<IncidentRow>(s.Command("""
            SELECT i.id AS "Id", i.incident_type_id AS "IncidentTypeId", t.name AS "TypeName", i.occurred_on AS "OccurredOn",
                   i.description AS "Description", i.reported_by AS "ReportedBy", i.action_taken AS "ActionTaken",
                   i.follow_up AS "FollowUp", i.status AS "Status", i.resolved_on AS "ResolvedOn", i.informed_on AS "InformedOn",
                   i.acknowledged_on AS "AcknowledgedOn", c.number AS "CaseNumber",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'incident' AND l.team_record_id = i.id)::int AS "FileCount",
                   i.xmin::text::bigint AS "Version"
              FROM mcm.person_incident i
              JOIN mcm.incident_type t ON t.id = i.incident_type_id
              LEFT JOIN mcm.case_file c ON c.id = i.case_id
             WHERE i.person_id = @personId
             ORDER BY i.occurred_on DESC, i.created_at DESC
            """, args, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, new { userId = s.UserId, personId }, ct);
        await s.CommitAsync(ct);
    }

    public async Task<Guid> InsertIncidentAsync(Guid personId, PersonIncidentData incident, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        await using var s = await sessions.BeginAsync(ct);
        var args = await IncidentArgsAsync(s, personId, incident, ct);
        await EnsureCanEditAsync(s, args, ct);
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.person_incident (person_id, incident_type_id, occurred_on, description, reported_by, action_taken,
                                             follow_up, status, resolved_on, informed_on, acknowledged_on, case_id)
            VALUES (@personId, @IncidentTypeId, @OccurredOn::date, @Description, @ReportedBy, @ActionTaken,
                    @FollowUp, @Status, @ResolvedOn::date, @InformedOn::date, @AcknowledgedOn::date, @caseId)
            RETURNING id
            """, args, ct)));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UpdateIncidentAsync(Guid personId, PersonIncidentData incident, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(incident);
        await using var s = await sessions.BeginAsync(ct);
        var args = await IncidentArgsAsync(s, personId, incident, ct);
        await EnsureCanEditAsync(s, args, ct);
        // A correction is an edit; the change log keeps the earlier text (TEAM-27).
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.person_incident
               SET incident_type_id = @IncidentTypeId, occurred_on = @OccurredOn::date, description = @Description,
                   reported_by = @ReportedBy, action_taken = @ActionTaken, follow_up = @FollowUp, status = @Status,
                   resolved_on = @ResolvedOn::date, informed_on = @InformedOn::date, acknowledged_on = @AcknowledgedOn::date,
                   case_id = @caseId
             WHERE id = @Id AND person_id = @personId AND xmin::text::bigint = @Version
            """, args, ct)));
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<PersonMilestoneData>?> GetMilestonesAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT mcm.can_see_milestones(@userId, @personId)
                   AND mcm.is_team_person(@personId)
                   AND EXISTS (SELECT 1 FROM mcm.person WHERE id = @personId AND merged_into IS NULL)
                """, args, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<MilestoneRow>(s.Command("""
            SELECT m.id AS "Id", m.milestone_type_id AS "MilestoneTypeId", t.name AS "TypeName", m.occurred_on AS "OccurredOn",
                   m.note AS "Note", u.display_name AS "RecordedByName", m.xmin::text::bigint AS "Version"
              FROM mcm.person_milestone m
              JOIN mcm.milestone_type t ON t.id = m.milestone_type_id
              LEFT JOIN mcm.app_user u ON u.id = m.recorded_by
             WHERE m.person_id = @personId
             ORDER BY m.occurred_on DESC, m.created_at DESC
            """, args, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<Guid> InsertMilestoneAsync(Guid personId, PersonMilestoneData milestone, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(milestone);
        await using var s = await sessions.BeginAsync(ct);
        var args = MilestoneArgs(s, personId, milestone);
        await EnsureCanEditAsync(s, args, ct);
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.person_milestone (person_id, milestone_type_id, occurred_on, note, recorded_by)
            VALUES (@personId, @MilestoneTypeId, @OccurredOn::date, @Note, @userId)
            RETURNING id
            """, args, ct)));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UpdateMilestoneAsync(Guid personId, PersonMilestoneData milestone, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(milestone);
        await using var s = await sessions.BeginAsync(ct);
        var args = MilestoneArgs(s, personId, milestone);
        await EnsureCanEditAsync(s, args, ct);
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.person_milestone
               SET milestone_type_id = @MilestoneTypeId, occurred_on = @OccurredOn::date, note = @Note
             WHERE id = @Id AND person_id = @personId AND xmin::text::bigint = @Version
            """, args, ct)));
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    public async Task DeleteMilestoneAsync(Guid personId, Guid id, long version, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId, id, version };
        await EnsureCanEditAsync(s, args, ct);
        var count = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.person_milestone WHERE id = @id AND person_id = @personId AND xmin::text::bigint = @version", args, ct));
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    public Task<IReadOnlyList<LookupData>> ListIncidentTypesAsync(CancellationToken ct = default) => ListTypesAsync("incident_type", ct);

    public Task<IReadOnlyList<LookupData>> ListMilestoneTypesAsync(CancellationToken ct = default) => ListTypesAsync("milestone_type", ct);

    public async Task<TimelineData?> GetTimelineAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        var access = await s.Connection.QuerySingleAsync<(bool Full, bool Own)>(s.Command($"""
            SELECT ({CanEditSql}) AS full_view,
                   EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.status = 'active' AND u.person_id = @personId
                             AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)) AS own_view
            """, args, ct));
        if (!access.Full && !access.Own)
        {
            await s.CommitAsync(ct);
            return null;
        }
        // Built from what is already recorded (TEAM-28). The person's own view leaves out
        // screenings, references, case assignments and incidents (TEAM-30).
        var rows = await s.Connection.QueryAsync<TimelineRow>(s.Command("""
            WITH entries AS (
                -- A position's notes are the Directors' (TEAM-30): not on the member's own view.
                SELECT a.started_on AS on_date, 'position' AS kind, 'Started as ' || t.name AS what,
                       CASE WHEN @full THEN a.notes END AS detail, 1 AS ord
                  FROM mcm.person_affiliation a JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id
                 WHERE a.person_id = @personId AND a.started_on IS NOT NULL AND a.started_on <= mcm.local_today()
                UNION ALL
                SELECT a.ended_on, 'position', 'Ended as ' || t.name, NULL, 9
                  FROM mcm.person_affiliation a JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id
                 WHERE a.person_id = @personId AND a.ended_on IS NOT NULL AND a.ended_on <= mcm.local_today()
                UNION ALL
                SELECT pt.completed_on, 'training', 'Completed ' || t.name, NULL, 2
                  FROM mcm.person_training pt JOIN mcm.training_type t ON t.id = pt.training_type_id
                 WHERE pt.person_id = @personId
                UNION ALL
                -- Expired, unless renewed by then.
                SELECT pt.expires_on, 'training', t.name || ' expired', NULL, 8
                  FROM mcm.person_training pt JOIN mcm.training_type t ON t.id = pt.training_type_id
                 WHERE pt.person_id = @personId AND pt.expires_on < mcm.local_today()
                   AND NOT EXISTS (SELECT 1 FROM mcm.person_training r
                                    WHERE r.person_id = pt.person_id AND r.training_type_id = pt.training_type_id
                                      AND r.completed_on > pt.completed_on AND r.completed_on <= pt.expires_on)
                UNION ALL
                SELECT ps.completed_on, 'screening', t.name || ' completed',
                       CASE ps.status WHEN 'cleared' THEN 'Cleared' WHEN 'needs_review' THEN 'Needs review'
                                      WHEN 'expired' THEN 'Expired' ELSE 'Pending' END, 3
                  FROM mcm.person_screening ps JOIN mcm.screening_type t ON t.id = ps.screening_type_id
                 WHERE @full AND ps.person_id = @personId AND ps.completed_on IS NOT NULL
                UNION ALL
                SELECT ps.expires_on, 'screening', t.name || ' expired', NULL, 8
                  FROM mcm.person_screening ps JOIN mcm.screening_type t ON t.id = ps.screening_type_id
                 WHERE @full AND ps.person_id = @personId AND ps.expires_on < mcm.local_today()
                   AND NOT EXISTS (SELECT 1 FROM mcm.person_screening r
                                    WHERE r.person_id = ps.person_id AND r.screening_type_id = ps.screening_type_id
                                      AND r.completed_on > ps.completed_on AND r.completed_on <= ps.expires_on)
                UNION ALL
                SELECT r.received_on, 'reference', 'Reference received from ' || r.referee_name, r.relationship, 4
                  FROM mcm.person_reference r
                 WHERE @full AND r.person_id = @personId AND r.received_on IS NOT NULL
                UNION ALL
                SELECT (ca.assigned_at AT TIME ZONE 'America/Chicago')::date, 'case', 'Assigned to case ' || c.number,
                       CASE WHEN ca.is_lead THEN 'Lead' END, 5
                  FROM mcm.case_assignment ca
                  JOIN mcm.case_file c ON c.id = ca.case_id
                  JOIN mcm.app_user u ON u.id = ca.user_id
                 WHERE @full AND u.person_id = @personId
                UNION ALL
                SELECT (ca.ended_at AT TIME ZONE 'America/Chicago')::date, 'case', 'Left case ' || c.number, NULL, 9
                  FROM mcm.case_assignment ca
                  JOIN mcm.case_file c ON c.id = ca.case_id
                  JOIN mcm.app_user u ON u.id = ca.user_id
                 WHERE @full AND u.person_id = @personId AND ca.ended_at IS NOT NULL
                UNION ALL
                SELECT i.occurred_on, 'incident', t.name,
                       CASE i.status WHEN 'resolved' THEN 'Resolved ' || to_char(i.resolved_on, 'YYYY-MM-DD') ELSE 'Open' END, 6
                  FROM mcm.person_incident i JOIN mcm.incident_type t ON t.id = i.incident_type_id
                 WHERE @full AND i.person_id = @personId
                UNION ALL
                SELECT m.occurred_on, 'milestone', t.name, m.note, 7
                  FROM mcm.person_milestone m JOIN mcm.milestone_type t ON t.id = m.milestone_type_id
                 WHERE m.person_id = @personId
                UNION ALL
                -- VOL-6: each year's volunteer hours (by the day an entry starts), for the person
                -- and Directors (mcm.can_see_time).
                -- Years up to this one: hours logged ahead (a planned event) wait for their year.
                SELECT least(make_date(y.year, 12, 31), mcm.local_today()), 'hours',
                       'Volunteer hours in ' || y.year || ': ' || trim_scale(y.hours)::text, NULL, 10
                  FROM (SELECT extract(year FROM e.worked_on)::int AS year, sum(e.hours) AS hours
                          FROM mcm.time_entry e
                         WHERE e.person_id = @personId AND mcm.can_see_time(@userId, @personId)
                           AND extract(year FROM e.worked_on) <= extract(year FROM mcm.local_today())
                         GROUP BY 1) y
            )
            SELECT on_date AS "On", kind AS "Kind", what AS "What", detail AS "Detail"
              FROM entries
             ORDER BY on_date, ord, what
            """, new { personId, userId = s.UserId, full = access.Full }, ct));
        await s.CommitAsync(ct);
        return new TimelineData(access.Full, [.. rows.Select(r => new TimelineEntryData(DateOnly.FromDateTime(r.On), r.Kind, r.What, r.Detail))]);
    }

    private async Task<IReadOnlyList<LookupData>> ListTypesAsync(string table, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command(
            $"SELECT id AS \"Id\", name AS \"Name\", NULL::text AS \"Code\" FROM mcm.{table} WHERE NOT retired ORDER BY sort_order, name",
            null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static async Task EnsureCanEditAsync(DbSession s, object args, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
            throw new ChangeRefusedException(Refusal);
    }

    private static async Task<DynamicParameters> IncidentArgsAsync(DbSession s, Guid personId, PersonIncidentData x, CancellationToken ct)
    {
        Guid? caseId = null;
        if (!string.IsNullOrWhiteSpace(x.CaseNumber))
            caseId = await s.Connection.ExecuteScalarAsync<Guid?>(s.Command(
                "SELECT id FROM mcm.case_file WHERE number = @number", new { number = x.CaseNumber.Trim() }, ct))
                ?? throw new ChangeRefusedException("There is no case with that number.");
        var args = new DynamicParameters();
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        args.Add("Id", x.Id);
        args.Add("IncidentTypeId", x.IncidentTypeId);
        args.Add("OccurredOn", x.OccurredOn.ToDateTime(TimeOnly.MinValue));
        args.Add("Description", x.Description);
        args.Add("ReportedBy", x.ReportedBy);
        args.Add("ActionTaken", x.ActionTaken);
        args.Add("FollowUp", x.FollowUp);
        args.Add("Status", IncidentStatus.All.Contains(x.Status) ? x.Status : throw new ChangeRefusedException("Choose open or resolved."));
        args.Add("ResolvedOn", x.ResolvedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("InformedOn", x.InformedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("AcknowledgedOn", x.AcknowledgedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("caseId", caseId);
        args.Add("Version", x.Version);
        return args;
    }

    private static DynamicParameters MilestoneArgs(DbSession s, Guid personId, PersonMilestoneData x)
    {
        var args = new DynamicParameters();
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        args.Add("Id", x.Id);
        args.Add("MilestoneTypeId", x.MilestoneTypeId);
        args.Add("OccurredOn", x.OccurredOn.ToDateTime(TimeOnly.MinValue));
        args.Add("Note", x.Note);
        args.Add("Version", x.Version);
        return args;
    }

    private static async Task<T> RefusalsAsync<T>(Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            throw new ChangeRefusedException("Check the entry: it needs a description and a date; a resolved one needs its resolution date; and no date (resolved, told, acknowledged) can be before it happened, or acknowledged before told.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new ChangeRefusedException("That type isn't on the list.");
        }
    }

    private sealed class IncidentRow
    {
        public Guid Id { get; set; }
        public Guid IncidentTypeId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public DateTime OccurredOn { get; set; }
        public string Description { get; set; } = string.Empty;
        public string? ReportedBy { get; set; }
        public string? ActionTaken { get; set; }
        public string? FollowUp { get; set; }
        public string Status { get; set; } = IncidentStatus.Open;
        public DateTime? ResolvedOn { get; set; }
        public DateTime? InformedOn { get; set; }
        public DateTime? AcknowledgedOn { get; set; }
        public string? CaseNumber { get; set; }
        public int FileCount { get; set; }
        public long Version { get; set; }

        public PersonIncidentData ToData() => new(Id, IncidentTypeId, TypeName, DateOnly.FromDateTime(OccurredOn), Description,
            ReportedBy, ActionTaken, FollowUp, Status, TaskDal.Date(ResolvedOn), TaskDal.Date(InformedOn), TaskDal.Date(AcknowledgedOn),
            CaseNumber, FileCount, Version);
    }

    private sealed class MilestoneRow
    {
        public Guid Id { get; set; }
        public Guid MilestoneTypeId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public DateTime OccurredOn { get; set; }
        public string? Note { get; set; }
        public string? RecordedByName { get; set; }
        public long Version { get; set; }

        public PersonMilestoneData ToData() => new(Id, MilestoneTypeId, TypeName, DateOnly.FromDateTime(OccurredOn), Note, RecordedByName, Version);
    }

    private sealed class TimelineRow
    {
        public DateTime On { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string What { get; set; } = string.Empty;
        public string? Detail { get; set; }
    }
}
