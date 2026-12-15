using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Every query filters with <c>mcm.can_see_case</c> for the session's user, so a case the user
/// may not see is never read from the database (CASE-8, SEC-2). Assignment changes check the
/// Director role in SQL.
/// </summary>
public sealed class CaseDal(DbSessionFactory sessions) : ICaseDal
{
    private const string SummarySql = """
        SELECT c.id AS "Id",
               c.number AS "Number",
               c.status AS "Status",
               c.opened_at AS "OpenedAt",
               c.closed_at AS "ClosedAt",
               (SELECT u.display_name
                  FROM mcm.case_assignment a
                  JOIN mcm.app_user u ON u.id = a.user_id
                 WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL) AS "LeadDisplayName",
               mcm.can_edit_case(@userId, c.id) AS "CanEdit"
          FROM mcm.case_file c
         WHERE mcm.can_see_case(@userId, c.id)
        """;

    public async Task<IReadOnlyList<CaseSummaryData>> ListVisibleAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<CaseRow>(s.Command(
            SummarySql + " ORDER BY c.opened_at DESC", new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<CaseSummaryData?> GetVisibleAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<CaseRow>(s.Command(
            SummarySql + " AND c.id = @caseId", new { userId = s.UserId, caseId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<CaseDetailData?> GetAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<DetailRow>(s.Command("""
            SELECT c.id AS "Id", c.number AS "Number", c.status AS "Status", c.opened_at AS "OpenedAt",
                   c.closed_at AS "ClosedAt", oc.name AS "OpeningCategory", cc.name AS "CurrentCategory", c.current_category_id AS "CurrentCategoryId",
                   xc.name AS "ClosingCategory", c.missing_since AS "MissingSince", c.reported_on AS "ReportedOn",
                   c.located_on AS "LocatedOn", c.closure_reason AS "ClosureReason",
                   -- The source inquiry only for those who may see it (TEAM-10, TEAM-11).
                   CASE WHEN mcm.can_see_inquiry(@userId, i.id) THEN i.id END AS "InquiryId",
                   CASE WHEN mcm.can_see_inquiry(@userId, i.id) THEN i.number END AS "InquiryNumber",
                   mcm.can_edit_case(@userId, c.id) AS "CanEdit",
                   mcm.user_has_role(@userId, 'director') AND NOT mcm.is_case_participant(@userId, c.id) AS "IsDirector",
                   c.xmin::text::bigint AS "Version", c.back_entered AS "BackEntered"
              FROM mcm.case_file c
              JOIN mcm.case_category oc ON oc.id = c.opening_category_id
              JOIN mcm.case_category cc ON cc.id = c.current_category_id
              LEFT JOIN mcm.case_category xc ON xc.id = c.closing_category_id
              LEFT JOIN mcm.intake x ON x.case_id = c.id
              LEFT JOIN mcm.inquiry i ON i.id = x.inquiry_id
             WHERE c.id = @caseId AND mcm.can_see_case(@userId, c.id)
            """, new { caseId, userId = s.UserId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var assignments = await s.Connection.QueryAsync<AssignmentRow>(s.Command("""
            SELECT a.id AS "Id", a.user_id AS "UserId", u.display_name AS "UserName", a.access AS "Access",
                   a.is_lead AS "IsLead", a.assigned_at AS "AssignedAt", b.display_name AS "AssignedBy", a.ended_at AS "EndedAt"
              FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id
              LEFT JOIN mcm.app_user b ON b.id = a.assigned_by
             WHERE a.case_id = @caseId
             ORDER BY a.ended_at IS NOT NULL, a.is_lead DESC, a.assigned_at, a.id
            """, new { caseId }, ct));
        var history = await s.Connection.QueryAsync<StatusRow>(s.Command("""
            SELECT h.from_status AS "FromStatus", h.to_status AS "ToStatus", h.reason AS "Reason",
                   h.changed_at AS "ChangedAt", u.display_name AS "ChangedBy"
              FROM mcm.case_status_history h
              LEFT JOIN mcm.app_user u ON u.id = h.changed_by
             WHERE h.case_id = @caseId
             ORDER BY h.changed_at, h.id
            """, new { caseId }, ct));
        await s.CommitAsync(ct);
        return new CaseDetailData(row.Id, row.Number, row.Status, row.OpenedAt, row.ClosedAt, row.OpeningCategory,
            row.CurrentCategory, row.CurrentCategoryId, row.ClosingCategory, TaskDal.Date(row.MissingSince), TaskDal.Date(row.ReportedOn),
            TaskDal.Date(row.LocatedOn), row.ClosureReason, row.InquiryId, row.InquiryNumber, row.CanEdit, row.IsDirector,
            row.Version,
            [.. assignments.Select(a => new CaseAssignmentData(a.Id, a.UserId, a.UserName, a.Access, a.IsLead, a.AssignedAt, a.AssignedBy, a.EndedAt))],
            [.. history.Select(h => new CaseStatusChangeData(h.FromStatus, h.ToStatus, h.Reason, h.ChangedAt, h.ChangedBy))],
            row.BackEntered);
    }

    public async Task<long> UpdateAsync(CaseUpdateData update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        CheckDates(update.MissingSince, update.ReportedOn, update.LocatedOn);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_case(@userId, @id)", new { userId = s.UserId, id = update.Id }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
        // The missing date decides who is an adult (CASE-18), and so which forms count.
        var before = await ConsentChecks.CoveredServicesAsync(s, update.Id, ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.case_file
               SET missing_since = @MissingSince, reported_on = @ReportedOn, located_on = @LocatedOn
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, update, ct))
            ?? throw new ConcurrencyException("Someone else saved this case after you opened it. Reload to see their changes, then make yours again.");
        await ConsentChecks.TakeDownLostAsync(s, update.Id, before, "A consent form no longer counts after the case's dates changed (CASE-30).", ct);
        await s.CommitAsync(ct);
        return version;
    }

    // --- Assignments ---

    public async Task<IReadOnlyList<AssignmentCandidateData>> ListCandidatesAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_case(@userId, @caseId) AND NOT mcm.is_case_participant(@userId, @caseId)",
                new { userId = s.UserId, caseId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't manage its assignments.");
        var rows = await s.Connection.QueryAsync<CandidateRow>(s.Command("""
            SELECT u.id AS "UserId", u.display_name AS "Name", u.person_id AS "PersonId",
                   coalesce((SELECT array_agg(k.name ORDER BY k.name) FROM mcm.person_skill ps
                               JOIN mcm.skill k ON k.id = ps.skill_id WHERE ps.person_id = u.person_id), '{}') AS "Skills",
                   coalesce((SELECT array_agg(l.name ORDER BY pl.is_primary DESC, l.name) FROM mcm.person_language pl
                               JOIN mcm.language l ON l.id = pl.language_id WHERE pl.person_id = u.person_id), '{}') AS "Languages",
                   EXISTS (SELECT 1 FROM mcm.case_assignment a
                            WHERE a.case_id = @caseId AND a.user_id = u.id AND a.ended_at IS NULL) AS "IsAssigned",
                   -- TEAM-7: they take part in this case themselves.
                   coalesce((SELECT array_agg(cp.role ORDER BY cp.role) FROM mcm.case_participant cp
                              WHERE cp.case_id = @caseId AND cp.person_id = u.person_id), '{}') AS "CaseRoles",
                   -- TEAM-7: they have a recorded relationship (PER-7) with someone who takes part.
                   coalesce((SELECT array_agg(x.label ORDER BY x.label) FROM (
                              SELECT CASE WHEN mcm.can_see_client_data(@userId, u.person_id) AND mcm.can_see_client_data(@userId, o.id)
                                          THEN mcm.relationship_label(r.kind, r.person_a_id = u.person_id) || ' '
                                               || coalesce(nullif(concat_ws(' ', nullif(o.given_name, ''), nullif(o.family_name, '')), ''), '(no name)')
                                          ELSE '' END AS label
                                FROM mcm.person_relationship r
                                JOIN mcm.person o ON o.id = CASE WHEN r.person_a_id = u.person_id THEN r.person_b_id ELSE r.person_a_id END
                               WHERE u.person_id IN (r.person_a_id, r.person_b_id)
                                 AND EXISTS (SELECT 1 FROM mcm.case_participant cp WHERE cp.case_id = @caseId AND cp.person_id = o.id)) x),
                            '{}') AS "Relationships",
                   coalesce((SELECT array_agg(DISTINCT o.id)
                               FROM mcm.person_relationship r
                               JOIN mcm.person o ON o.id = CASE WHEN r.person_a_id = u.person_id THEN r.person_b_id ELSE r.person_a_id END
                              WHERE u.person_id IN (r.person_a_id, r.person_b_id)
                                AND mcm.can_see_client_data(@userId, u.person_id) AND mcm.can_see_client_data(@userId, o.id)
                                AND EXISTS (SELECT 1 FROM mcm.case_participant cp WHERE cp.case_id = @caseId AND cp.person_id = o.id)),
                            '{}') AS "RelatedPersonIds"
              FROM mcm.app_user u
             WHERE u.status = 'active' AND mcm.user_has_role(u.id, 'case_worker')
             ORDER BY u.display_name
            """, new { caseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new AssignmentCandidateData(r.UserId, r.Name, r.PersonId, r.Skills, r.Languages, r.IsAssigned, r.CaseRoles, r.Relationships, r.RelatedPersonIds))];
    }

    public async Task<Guid> AssignAsync(Guid caseId, Guid userId, string access, bool makeLead, CancellationToken ct = default)
    {
        CheckAccess(access);
        if (makeLead && access != CaseAccess.Edit)
            throw new ChangeRefusedException("The lead contact needs edit access (CASE-26).");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var status = await LockCaseAsync(s, caseId, ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE id = @userId AND status = 'active' AND mcm.user_has_role(id, 'case_worker'))",
                new { userId }, ct)))
            throw new ChangeRefusedException("Only an active case worker can be assigned to a case (CASE-8).");
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.case_assignment WHERE case_id = @caseId AND user_id = @userId AND ended_at IS NULL)
                """, new { caseId, userId }, ct)))
            throw new ChangeRefusedException("They're already assigned to this case.");
        var hasLead = await HasLeadAsync(s, caseId, ct);
        // An open case always has a lead once anyone works on it: the first edit assignment is the lead.
        var lead = access == CaseAccess.Edit && (makeLead || (status == "open" && !hasLead));
        if (lead && hasLead)
            await ClearLeadAsync(s, caseId, ct);
        // The case's first case worker gets the standard opening tasks (CASE-10).
        if (lead && status == "open")
            await CaseTaskTemplates.CreateOpeningAsync(s, caseId, userId, ct);
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.case_assignment (case_id, user_id, access, is_lead, assigned_by)
            VALUES (@caseId, @userId, @access, @lead, @by)
            RETURNING id
            """, new { caseId, userId, access, lead, by = s.UserId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task EndAssignmentAsync(Guid caseId, Guid assignmentId, Guid? newLeadAssignmentId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var status = await LockCaseAsync(s, caseId, ct);
        var ending = await ActiveAssignmentAsync(s, caseId, assignmentId, ct);
        if (ending.IsLead && status == "open")
        {
            var others = await s.Connection.ExecuteScalarAsync<int>(s.Command("""
                SELECT count(*)::integer FROM mcm.case_assignment
                 WHERE case_id = @caseId AND ended_at IS NULL AND id <> @assignmentId
                """, new { caseId, assignmentId }, ct));
            if (others > 0)
            {
                if (newLeadAssignmentId is not { } next || next == assignmentId)
                    throw new ChangeRefusedException("Choose the new lead contact in the same step (CASE-26).");
                var nextRow = await ActiveAssignmentAsync(s, caseId, next, ct);
                if (nextRow.Access != CaseAccess.Edit)
                    throw new ChangeRefusedException("The lead contact needs edit access (CASE-26).");
            }
        }
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_assignment SET ended_at = now(), is_lead = false WHERE id = @assignmentId",
            new { assignmentId }, ct));
        if (ending.IsLead && newLeadAssignmentId is { } newLead && newLead != assignmentId)
        {
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.case_assignment SET is_lead = true WHERE id = @newLead AND case_id = @caseId AND ended_at IS NULL AND access = 'edit'",
                new { newLead, caseId }, ct));
        }
        await s.CommitAsync(ct);
    }

    public async Task SetLeadAsync(Guid caseId, Guid assignmentId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        await LockCaseAsync(s, caseId, ct);
        var row = await ActiveAssignmentAsync(s, caseId, assignmentId, ct);
        if (row.Access != CaseAccess.Edit)
            throw new ChangeRefusedException("The lead contact needs edit access (CASE-26).");
        if (!row.IsLead)
        {
            await ClearLeadAsync(s, caseId, ct);
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.case_assignment SET is_lead = true WHERE id = @assignmentId", new { assignmentId }, ct));
        }
        await s.CommitAsync(ct);
    }

    public async Task SetAccessAsync(Guid caseId, Guid assignmentId, string access, CancellationToken ct = default)
    {
        CheckAccess(access);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var status = await LockCaseAsync(s, caseId, ct);
        var row = await ActiveAssignmentAsync(s, caseId, assignmentId, ct);
        if (row.IsLead && access != CaseAccess.Edit)
            throw new ChangeRefusedException("The lead contact keeps edit access; choose another lead first (CASE-26).");
        // As when assigning: an open case with no lead gets its first editor as the lead.
        var lead = access == CaseAccess.Edit && status == "open" && !await HasLeadAsync(s, caseId, ct);
        if (lead && row.Access != CaseAccess.Edit)
        {
            // A first editor this way gets the standard opening tasks too (CASE-10).
            var userId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "SELECT user_id FROM mcm.case_assignment WHERE id = @assignmentId", new { assignmentId }, ct));
            await CaseTaskTemplates.CreateOpeningAsync(s, caseId, userId, ct);
        }
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_assignment SET access = @access, is_lead = is_lead OR @lead WHERE id = @assignmentId AND (access <> @access OR @lead)",
            new { assignmentId, access, lead }, ct));
        await s.CommitAsync(ct);
    }

    /// <summary>Key dates are in the past and in order (missing, then reported or located).</summary>
    internal static void CheckDates(DateOnly? missingSince, DateOnly? reportedOn, DateOnly? locatedOn)
    {
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        if (missingSince > today || reportedOn > today || locatedOn > today)
            throw new ChangeRefusedException("A key date can't be in the future.");
        if (missingSince is { } missing && reportedOn is { } reported && reported < missing)
            throw new ChangeRefusedException("The report date can't be before the missing-since date.");
        if (missingSince is { } m && locatedOn is { } located && located < m)
            throw new ChangeRefusedException("The located date can't be before the missing-since date.");
    }

    private static void CheckAccess(string access)
    {
        if (access is not (CaseAccess.Edit or CaseAccess.Read))
            throw new ChangeRefusedException("Choose edit or read-only access.");
    }

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only a Director assigns people to cases (CASE-8).");
    }

    /// <summary>Locks the case row for the rest of the transaction, so assignment changes happen one at a time.</summary>
    private static async Task<string> LockCaseAsync(DbSession s, Guid caseId, CancellationToken ct)
        => await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
               "SELECT status FROM mcm.case_file WHERE id = @caseId AND mcm.can_see_case(@userId, id) AND NOT mcm.is_case_participant(@userId, id) FOR UPDATE",
               new { caseId, userId = s.UserId }, ct))
           ?? throw new RecordNotFoundException("That case doesn't exist, or you can't manage its assignments.");

    private static Task<bool> HasLeadAsync(DbSession s, Guid caseId, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.case_assignment WHERE case_id = @caseId AND is_lead AND ended_at IS NULL)",
            new { caseId }, ct));

    private static Task ClearLeadAsync(DbSession s, Guid caseId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_assignment SET is_lead = false WHERE case_id = @caseId AND is_lead AND ended_at IS NULL",
            new { caseId }, ct));

    private static async Task<ActiveRow> ActiveAssignmentAsync(DbSession s, Guid caseId, Guid assignmentId, CancellationToken ct)
        => await s.Connection.QuerySingleOrDefaultAsync<ActiveRow>(s.Command("""
               SELECT access AS "Access", is_lead AS "IsLead" FROM mcm.case_assignment
                WHERE id = @assignmentId AND case_id = @caseId AND ended_at IS NULL
               """, new { assignmentId, caseId }, ct))
           ?? throw new ChangeRefusedException("That assignment has already ended.");

    private sealed class CaseRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? LeadDisplayName { get; set; }
        public bool CanEdit { get; set; }

        public CaseSummaryData ToData() => new(
            Id, Number, Status,
            new DateTimeOffset(DateTime.SpecifyKind(OpenedAt, DateTimeKind.Utc)),
            ClosedAt is { } closed ? new DateTimeOffset(DateTime.SpecifyKind(closed, DateTimeKind.Utc)) : null,
            LeadDisplayName, CanEdit);
    }

    public async Task<IReadOnlyList<CaseTimelineData>?> GetTimelineAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var visible = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @caseId AND mcm.can_see_case(@userId, id))",
            new { caseId, userId = s.UserId }, ct));
        if (!visible)
        {
            await s.CommitAsync(ct);
            return null;
        }

        // Entries go by day in America/Chicago; on each day, dates without a time (a form's
        // signing date, publicity dates) come after that day's timed entries.
        var rows = await s.Connection.QueryAsync<TimelineRow>(s.Command("""
            WITH entries AS (
                SELECT c.opened_at AS at, false AS date_only, 'case' AS kind, 'Case opened' AS title,
                       'Opening category: ' || oc.name AS detail, c.created_by AS who, NULL::uuid AS link_id, 0 AS ord
                  FROM mcm.case_file c JOIN mcm.case_category oc ON oc.id = c.opening_category_id
                 WHERE c.id = @caseId
                UNION ALL
                SELECT h.changed_at, false, 'status',
                       CASE h.to_status WHEN 'closed' THEN 'Case closed' WHEN 'open' THEN 'Case reopened'
                                        ELSE 'Status changed to ' || h.to_status END,
                       h.reason, h.changed_by, NULL, 1
                  FROM mcm.case_status_history h
                 WHERE h.case_id = @caseId AND h.from_status IS NOT NULL
                UNION ALL
                SELECT g.changed_at, false, 'category', 'Category changed to ' || t.name,
                       'From ' || f.name || coalesce('. ' || nullif(g.reason, ''), ''), g.changed_by, NULL, 2
                  FROM mcm.case_category_change g
                  JOIN mcm.case_category f ON f.id = g.from_category_id
                  JOIN mcm.case_category t ON t.id = g.to_category_id
                 WHERE g.case_id = @caseId
                UNION ALL
                SELECT r.requested_at, false, 'closure', 'Closure requested', r.reason, r.requested_by, NULL, 3
                  FROM mcm.case_closure_request r WHERE r.case_id = @caseId
                UNION ALL
                SELECT r.decided_at, false, 'closure', 'Closure request ' || r.decision, r.decision_note, r.decided_by, NULL, 4
                  FROM mcm.case_closure_request r WHERE r.case_id = @caseId AND r.decided_at IS NOT NULL
                UNION ALL
                SELECT a.occurred_at, false, 'activity', t.name, left(a.narrative, 200), a.recorded_by, a.id, 5
                  FROM mcm.activity a JOIN mcm.activity_type t ON t.id = a.type_id
                 WHERE a.case_id = @caseId AND mcm.can_see_activity(@userId, a.id)
                UNION ALL
                SELECT l.created_at, false, 'file', 'File added', coalesce(nullif(d.description, ''), d.file_name),
                       l.linked_by, d.id, 6
                  FROM mcm.document d
                  JOIN LATERAL (SELECT l.created_at, l.linked_by FROM mcm.document_link l
                                 WHERE l.document_id = d.id
                                   AND (l.case_id = @caseId
                                        OR (l.team_kind IN ('consent', 'publicity', 'finding')
                                            AND mcm.case_record_case(l.team_kind, l.team_record_id) = @caseId))
                                 ORDER BY l.created_at LIMIT 1) l ON true
                 WHERE mcm.can_see_document(@userId, d.id)
                UNION ALL
                SELECT k.created_at, false, 'task', 'Task added: ' || k.title, NULL, k.created_by_user, k.id, 7
                  FROM mcm.task k
                 WHERE (k.case_id = @caseId OR k.publicity_id IN (SELECT p.id FROM mcm.publicity p WHERE p.case_id = @caseId))
                   AND mcm.can_see_task(@userId, k.id)
                UNION ALL
                SELECT k.completed_at, false, 'task',
                       CASE k.status WHEN 'cancelled' THEN 'Task cancelled: ' ELSE 'Task done: ' END || k.title,
                       left(k.completion_note, 200), k.completed_by, k.id, 8
                  FROM mcm.task k
                 WHERE (k.case_id = @caseId OR k.publicity_id IN (SELECT p.id FROM mcm.publicity p WHERE p.case_id = @caseId))
                   AND k.completed_at IS NOT NULL AND mcm.can_see_task(@userId, k.id)
                UNION ALL
                SELECT k.signed_on::timestamp AT TIME ZONE 'America/Chicago', true, 'consent', 'Consent form signed',
                       'Recorded by ' || r.display_name, NULL::uuid, k.id, 9
                  FROM mcm.consent k LEFT JOIN mcm.app_user r ON r.id = k.recorded_by
                 WHERE k.case_id = @caseId
                UNION ALL
                SELECT k.withdrawn_at, false, 'consent', 'Consent withdrawn', nullif(k.withdrawal_note, ''),
                       k.withdrawn_by, k.id, 10
                  FROM mcm.consent k
                 WHERE k.case_id = @caseId AND k.withdrawn_at IS NOT NULL
                UNION ALL
                SELECT x.started_on::timestamp AT TIME ZONE 'America/Chicago', true, 'publicity', 'Publicity started: ' || t.name,
                       nullif(x.where_ran, ''), x.recorded_by, x.id, 11
                  FROM mcm.publicity x JOIN mcm.publicity_type t ON t.id = x.type_id
                 WHERE x.case_id = @caseId
                UNION ALL
                SELECT x.ended_on::timestamp AT TIME ZONE 'America/Chicago', true, 'publicity', 'Publicity ended: ' || t.name,
                       nullif(x.where_ran, ''), NULL, x.id, 12
                  FROM mcm.publicity x JOIN mcm.publicity_type t ON t.id = x.type_id
                 WHERE x.case_id = @caseId AND x.ended_on IS NOT NULL
                UNION ALL
                SELECT x.referred_on::timestamp AT TIME ZONE 'America/Chicago', true, 'referral', 'Referred to ' || g.name,
                       left(x.reason, 200), x.recorded_by, x.id, 13
                  FROM mcm.referral x JOIN mcm.organization g ON g.id = x.organization_id
                 WHERE x.case_id = @caseId
                UNION ALL
                SELECT h.changed_at, false, 'referral',
                       'Referral to ' || g.name || ' ' || CASE h.to_status WHEN 'sent' THEN 'sent again' ELSE h.to_status END,
                       left(h.note, 200), h.changed_by, x.id, 14
                  FROM mcm.referral_status_history h
                  JOIN mcm.referral x ON x.id = h.referral_id
                  JOIN mcm.organization g ON g.id = x.organization_id
                 WHERE x.case_id = @caseId AND h.from_status IS NOT NULL
                UNION ALL
                SELECT f.checked_on::timestamp AT TIME ZONE 'America/Chicago', true, 'finding',
                       'Background finding: ' || CASE f.record_type WHEN 'criminal_case' THEN 'criminal case' WHEN 'arrest' THEN 'arrest'
                                                     WHEN 'warrant' THEN 'warrant' WHEN 'protection_order' THEN 'protection order'
                                                     WHEN 'registry_entry' THEN 'registry entry' ELSE 'other record' END,
                       CASE f.match_confidence WHEN 'confirmed' THEN 'Confirmed match' WHEN 'likely' THEN 'Possible match: likely, not confirmed' ELSE 'Possible match only' END,
                       f.checked_by, f.id, 15
                  FROM mcm.background_finding f
                 WHERE f.case_id = @caseId
            )
            SELECT e.at AS "At", e.date_only AS "DateOnly", e.kind AS "Kind", e.title AS "Title", e.detail AS "Detail",
                   u.display_name AS "Who", e.link_id AS "LinkId"
              FROM entries e LEFT JOIN mcm.app_user u ON u.id = e.who
             ORDER BY (e.at AT TIME ZONE 'America/Chicago')::date, e.date_only, e.at, e.ord, e.link_id
            """, new { caseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new CaseTimelineData(
            new DateTimeOffset(DateTime.SpecifyKind(r.At, DateTimeKind.Utc)), r.DateOnly, r.Kind, r.Title, r.Detail, r.Who, r.LinkId))];
    }

    private sealed class TimelineRow
    {
        public DateTime At { get; set; }
        public bool DateOnly { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Detail { get; set; }
        public string? Who { get; set; }
        public Guid? LinkId { get; set; }
    }

    private sealed class DetailRow
    {
        public bool BackEntered { get; set; }
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string OpeningCategory { get; set; } = string.Empty;
        public string CurrentCategory { get; set; } = string.Empty;
        public Guid CurrentCategoryId { get; set; }
        public string? ClosingCategory { get; set; }
        public DateTime? MissingSince { get; set; }
        public DateTime? ReportedOn { get; set; }
        public DateTime? LocatedOn { get; set; }
        public string? ClosureReason { get; set; }
        public Guid? InquiryId { get; set; }
        public string? InquiryNumber { get; set; }
        public bool CanEdit { get; set; }
        public bool IsDirector { get; set; }
        public long Version { get; set; }
    }

    private sealed class AssignmentRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Access { get; set; } = string.Empty;
        public bool IsLead { get; set; }
        public DateTime AssignedAt { get; set; }
        public string? AssignedBy { get; set; }
        public DateTime? EndedAt { get; set; }
    }

    private sealed class StatusRow
    {
        public string? FromStatus { get; set; }
        public string ToStatus { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public DateTime ChangedAt { get; set; }
        public string? ChangedBy { get; set; }
    }

    private sealed class CandidateRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public Guid? PersonId { get; set; }
        public string[] Skills { get; set; } = [];
        public string[] Languages { get; set; } = [];
        public bool IsAssigned { get; set; }
        public string[] CaseRoles { get; set; } = [];
        public string[] Relationships { get; set; } = [];
        public Guid[] RelatedPersonIds { get; set; } = [];
    }

    private sealed class ActiveRow
    {
        public string Access { get; set; } = string.Empty;
        public bool IsLead { get; set; }
    }
}
