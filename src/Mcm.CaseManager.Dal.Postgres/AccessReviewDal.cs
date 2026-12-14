using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The quarterly access review (AUD-5). Users and their access come from the current tables;
/// the changes in the period come from the change log (insert and delete of roles, sign-in
/// accounts and second steps; users added, disabled, enabled, or their second step reset).
/// </summary>
public sealed class AccessReviewDal(DbSessionFactory sessions) : IAccessReviewDal
{
    public async Task<AccessReviewData?> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@me, 'director')", new { me = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        // One more change than is listed, to tell whether any were left out.
        var args = new { me = s.UserId, from = from.UtcDateTime, to = to.UtcDateTime, limit = AccessReviewLimits.Changes + 1 };

        var users = (await s.Connection.QueryAsync<UserRow>(s.Command("""
            SELECT u.id AS "Id", u.display_name AS "Name", u.status = 'active' AS "IsActive",
                   coalesce((SELECT array_agg(r.role ORDER BY r.role) FROM mcm.app_user_role r WHERE r.user_id = u.id), '{}') AS "Roles",
                   coalesce((SELECT array_agg(l.provider ORDER BY l.provider) FROM mcm.user_login l WHERE l.user_id = u.id), '{}') AS "Providers",
                   EXISTS (SELECT 1 FROM mcm.user_credential c WHERE c.user_id = u.id) AS "HasSecondFactor",
                   u.second_factor_setup_open AS "SecondFactorSetupOpen",
                   u.last_sign_in AS "LastSignIn",
                   (SELECT count(*)::int FROM audit.access_log a
                     WHERE a.user_id = u.id AND a.action = 'sign-in' AND a.at >= @from AND a.at < @to) AS "SignInsInPeriod"
              FROM mcm.app_user u
             ORDER BY u.status <> 'active', lower(u.display_name), u.id
            """, args, ct))).ToList();

        var assignments = (await s.Connection.QueryAsync<AssignmentRow>(s.Command("""
            SELECT a.user_id AS "UserId", a.case_id AS "CaseId", c.number AS "CaseNumber", c.status = 'open' AS "CaseOpen",
                   a.is_lead AS "IsLead", a.access = 'edit' AS "CanEdit", mcm.can_see_case(@me, a.case_id) AS "Visible"
              FROM mcm.case_assignment a
              JOIN mcm.case_file c ON c.id = a.case_id
             WHERE a.ended_at IS NULL
             ORDER BY c.number
            """, args, ct))).ToLookup(a => a.UserId);

        var changes = (await s.Connection.QueryAsync<ChangeRow>(s.Command("""
            SELECT x.at AS "At", coalesce(b.display_name, CASE WHEN x.user_id IS NULL THEN x.db_login END) AS "ByName",
                   x.subject AS "UserId", coalesce(u.display_name, '(unknown user)') AS "UserName",
                   x.kind AS "Kind", x.value AS "Value"
              FROM (
                SELECT * FROM (
                 (SELECT c.at, c.id, c.user_id, c.db_login,
                         CASE WHEN c.table_name = 'mcm.app_user' THEN c.record_id
                              ELSE coalesce(c.new_values ->> 'user_id', c.old_values ->> 'user_id')::uuid END AS subject,
                         CASE
                             WHEN c.table_name = 'mcm.app_user_role' THEN
                                 CASE c.operation WHEN 'insert' THEN 'role-added' ELSE 'role-removed' END
                             WHEN c.table_name = 'mcm.user_login' THEN
                                 CASE c.operation WHEN 'insert' THEN 'account-added' ELSE 'account-removed' END
                             WHEN c.table_name = 'mcm.user_credential' THEN
                                 CASE c.operation WHEN 'insert' THEN 'second-step-added' ELSE 'second-step-removed' END
                             WHEN c.operation = 'insert' THEN 'user-added'
                             WHEN c.new_values ->> 'status' = 'disabled' THEN 'disabled'
                             WHEN c.new_values ->> 'status' = 'active' THEN 'enabled'
                             ELSE 'second-step-reset'
                         END AS kind,
                         CASE c.table_name
                             WHEN 'mcm.app_user_role' THEN coalesce(c.new_values ->> 'role', c.old_values ->> 'role')
                             WHEN 'mcm.user_login' THEN coalesce(c.new_values ->> 'provider', c.old_values ->> 'provider')
                             WHEN 'mcm.user_credential' THEN coalesce(c.new_values ->> 'kind', c.old_values ->> 'kind')
                         END AS value
                    FROM audit.change_log c
                   -- table_name first: the (table_name, record_id) index keeps this to the four
                   -- tables' entries rather than the whole change log.
                   WHERE c.table_name IN ('mcm.app_user', 'mcm.app_user_role', 'mcm.user_login', 'mcm.user_credential')
                     AND c.at >= @from AND c.at < @to
                     AND (   (c.table_name <> 'mcm.app_user' AND c.operation IN ('insert', 'delete'))
                          OR (c.table_name = 'mcm.app_user'
                              AND (c.operation = 'insert'
                                   OR (c.operation = 'update'
                                       AND (c.new_values ->> 'status' IS NOT NULL
                                            OR (c.new_values ->> 'second_factor_setup_open') = 'true'))))))
                 UNION ALL
                 -- A reset while setup was already open changes no column the change log keeps,
                 -- so it is found from the Directors' alert (one per Director: counted once).
                 (SELECT DISTINCT ON (c.txid, c.new_values ->> 'record_id')
                         c.at, c.id, c.user_id, c.db_login, (c.new_values ->> 'record_id')::uuid,
                         'second-step-reset', NULL::text
                    FROM audit.change_log c
                   WHERE c.table_name = 'mcm.alert' AND c.operation = 'insert'
                     AND c.at >= @from AND c.at < @to
                     AND c.new_values ->> 'kind' = 'second_factor_reset'
                     AND NOT EXISTS (
                         SELECT 1 FROM audit.change_log y
                          WHERE y.table_name = 'mcm.app_user' AND y.record_id = (c.new_values ->> 'record_id')::uuid
                            AND y.txid = c.txid AND y.new_values ->> 'second_factor_setup_open' = 'true')
                   ORDER BY c.txid, c.new_values ->> 'record_id', c.id)) z
                 ORDER BY z.at DESC, z.id DESC
                 LIMIT @limit) x
              LEFT JOIN mcm.app_user b ON b.id = x.user_id
              LEFT JOIN mcm.app_user u ON u.id = x.subject
             ORDER BY x.at, x.id
            """, args, ct))).ToList();
        var truncated = changes.Count > AccessReviewLimits.Changes;
        if (truncated)
            changes.RemoveAt(0);
        await s.CommitAsync(ct);

        return new AccessReviewData(
            [.. users.Select(u =>
            {
                var mine = assignments[u.Id].ToList();
                return new AccessReviewUserData(u.Id, u.Name, u.IsActive, u.Roles, u.Providers, u.HasSecondFactor,
                    u.SecondFactorSetupOpen, u.LastSignIn is { } at ? InquiryDal.Utc(at) : null, u.SignInsInPeriod,
                    [.. mine.Where(a => a.Visible).Select(a => new AccessReviewAssignmentData(a.CaseId, a.CaseNumber, a.CaseOpen, a.IsLead, a.CanEdit))],
                    mine.Count(a => !a.Visible));
            })],
            [.. changes.Select(c => new AccessChangeData(InquiryDal.Utc(c.At), c.ByName, c.UserId, c.UserName, c.Kind, c.Value))],
            truncated);
    }

    // A class, not a positional record: Dapper can't match text[] columns to constructor parameters.
    private sealed class UserRow
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = "";
        public bool IsActive { get; init; }
        public string[] Roles { get; init; } = [];
        public string[] Providers { get; init; } = [];
        public bool HasSecondFactor { get; init; }
        public bool SecondFactorSetupOpen { get; init; }
        public DateTime? LastSignIn { get; init; }
        public int SignInsInPeriod { get; init; }
    }

    private sealed record AssignmentRow(Guid UserId, Guid CaseId, string CaseNumber, bool CaseOpen, bool IsLead, bool CanEdit, bool Visible);

    private sealed record ChangeRow(DateTime At, string? ByName, Guid UserId, string UserName, string Kind, string? Value);
}
