using Dapper;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Standard follow-up tasks (CASE-10): each active template for a change in a case's status
/// becomes a task on the case, in the same transaction as the change.
/// </summary>
internal static class CaseTaskTemplates
{
    public const string Opened = "opened";
    public const string Closed = "closed";
    public const string Reopened = "reopened";

    /// <summary>
    /// Tasks for the case's closing or reopening, for its lead contact (CASE-26), or the user
    /// making the change when the case has none. Due counting from today in MCM's time zone.
    /// </summary>
    public static Task<int> CreateAsync(DbSession s, Guid caseId, string statusEvent, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.task (title, notes, owner_user_id, due_on, priority, case_id, template_id, created_by_user)
            SELECT t.name, t.definition,
                   coalesce((SELECT a.user_id FROM mcm.case_assignment a
                               JOIN mcm.app_user u ON u.id = a.user_id AND u.status = 'active'
                              WHERE a.case_id = @caseId AND a.is_lead AND a.ended_at IS NULL), @userId),
                   (now() AT TIME ZONE 'America/Chicago')::date + t.due_days, t.priority, @caseId, t.id, @userId
              FROM mcm.case_task_template t
             WHERE t.event = @statusEvent AND NOT t.retired
             ORDER BY t.sort_order, t.name
            """, new { caseId, statusEvent, userId = s.UserId }, ct));

    /// <summary>
    /// The opening tasks, for the case's first case worker (its lead): call before inserting their
    /// assignment, or before giving a read-only one edit access. Nothing happens when the case is
    /// closed, has had a case worker before, or already has a template's task. Due counting from
    /// the day the case opened, but never before today.
    /// </summary>
    public static Task<int> CreateOpeningAsync(DbSession s, Guid caseId, Guid leadUserId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.task (title, notes, owner_user_id, due_on, priority, case_id, template_id, created_by_user)
            SELECT t.name, t.definition, @leadUserId,
                   -- greatest() skips nulls: a template without a due date makes a task without one.
                   CASE WHEN t.due_days IS NOT NULL
                        THEN greatest((c.opened_at AT TIME ZONE 'America/Chicago')::date + t.due_days,
                                      (now() AT TIME ZONE 'America/Chicago')::date) END,
                   t.priority, c.id, t.id, @userId
              FROM mcm.case_file c
              JOIN mcm.case_task_template t ON t.event = 'opened' AND NOT t.retired
             -- A case from the paper files (HIST-1) began long before: it gets none.
             WHERE c.id = @caseId AND c.status = 'open' AND NOT c.back_entered
               AND NOT EXISTS (SELECT 1 FROM mcm.case_assignment a WHERE a.case_id = c.id AND a.access = 'edit')
               AND NOT EXISTS (SELECT 1 FROM mcm.task x WHERE x.case_id = c.id AND x.template_id = t.id)
             ORDER BY t.sort_order, t.name
            """, new { caseId, leadUserId, userId = s.UserId }, ct));
}
