using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Aggregate reports (RPT-1 to RPT-6). Counts only: no names, numbers or free text leave these
/// queries. Periods are MCM's dates (America/Chicago), both ends included.
/// </summary>
public sealed class ReportDal(DbSessionFactory sessions) : IReportDal
{
    private const string Local = "AT TIME ZONE 'America/Chicago')::date BETWEEN @from::date AND @to::date";

    // Tables over a lookup list (inquiry and activity types, categories) and fixed lists (decisions,
    // referral statuses, task timeliness) list every current value, 0 included, and a retired one
    // only when it has a count; the others (channels, age groups, agencies, languages) list only
    // values that have a count. RET-9: cases reduced to statistics count with live records, by the
    // month things happened: a month counts in the period that holds its first day, so periods that
    // split a month still add up.
    private const string StatisticsSql = $"""
        WITH case_age AS (
            SELECT c.id,
                   CASE WHEN count(cp.id) = 0 THEN 'Not recorded'
                        -- Checked first: bool_and skips an unknown age.
                        WHEN bool_or(a.grp IS NULL) THEN 'Age not known'
                        WHEN bool_and(a.grp = 'adult') THEN 'Adult'
                        WHEN bool_and(a.grp = 'minor') THEN 'Minor'
                        ELSE 'Adults and minors' END AS age
              FROM mcm.case_file c
              LEFT JOIN mcm.case_participant cp ON cp.case_id = c.id AND cp.role = 'subject'
              LEFT JOIN LATERAL (SELECT mcm.subject_age_group(c.id, cp.person_id) AS grp) a ON cp.id IS NOT NULL
             -- Only cases opened or closed in the period are counted by age.
             WHERE (c.opened_at {Local} OR (c.closed_at {Local}
             GROUP BY c.id
        ),
        sc AS (
            SELECT n.kind, n.key, sum(n.n)::int AS n
              FROM mcm.case_statistic_count n
             WHERE n.month BETWEEN @from::date AND @to::date AND (@withPaper OR NOT n.from_paper)
             GROUP BY n.kind, n.key
        ),
        so AS (
            SELECT s.* FROM mcm.case_statistic s WHERE s.opened_month BETWEEN @from::date AND @to::date AND (@withPaper OR NOT s.back_entered)
        ),
        sz AS (
            SELECT s.* FROM mcm.case_statistic s WHERE s.closed_month BETWEEN @from::date AND @to::date AND (@withPaper OR NOT s.closed_from_paper)
        )
        SELECT 'inquiries_type' AS "Table", t.name AS "Row", NULL AS "Column", t.sort_order AS "Sort",
               (count(i.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'inquiry_type' AND sc.key = t.id::text), 0))::int AS "Count"
          FROM mcm.inquiry_type t
          LEFT JOIN mcm.inquiry i ON i.type_id = t.id AND (i.received_at {Local} AND (@withPaper OR NOT i.back_entered)
         GROUP BY t.id HAVING NOT t.retired OR count(i.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'inquiry_type' AND sc.key = t.id::text), 0) > 0
        UNION ALL
        SELECT 'inquiries_channel', x.channel, NULL,
               coalesce(array_position(ARRAY['phone', 'email', 'web', 'in_person', 'other'], x.channel), 6), sum(x.n)::int
          FROM (SELECT coalesce(i.channel, 'not_recorded') AS channel, 1 AS n
                  FROM mcm.inquiry i WHERE (i.received_at {Local} AND (@withPaper OR NOT i.back_entered)
                UNION ALL
                SELECT sc.key, sc.n FROM sc WHERE sc.kind = 'inquiry_channel') x
         GROUP BY x.channel
        UNION ALL
        SELECT 'intake_decisions', d.decision, NULL, d.ord, (count(x.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'intake_decision' AND sc.key = d.decision), 0))::int
          FROM (VALUES ('accept', 1), ('decline', 2), ('refer', 3)) d (decision, ord)
          LEFT JOIN mcm.intake x ON x.decision = d.decision AND (x.assessed_at {Local}
                -- An intake goes with the case it opened (a live case opened from a paper inquiry is live
                -- work), and with its inquiry otherwise.
                AND (@withPaper OR NOT CASE WHEN x.case_id IS NOT NULL THEN mcm.from_paper(x.case_id, NULL, (x.assessed_at AT TIME ZONE 'America/Chicago')::date)
                                            ELSE mcm.from_paper(NULL, x.inquiry_id, (x.assessed_at AT TIME ZONE 'America/Chicago')::date) END)
         GROUP BY d.decision, d.ord
        UNION ALL
        SELECT 'cases_opened_category', k.name, NULL, k.sort_order,
               (count(c.id) + (SELECT count(*) FROM so WHERE so.opening_category_id = k.id))::int
          FROM mcm.case_category k
          LEFT JOIN mcm.case_file c ON c.opening_category_id = k.id AND (c.opened_at {Local} AND (@withPaper OR NOT c.back_entered)
         GROUP BY k.id HAVING NOT k.retired OR count(c.id) + (SELECT count(*) FROM so WHERE so.opening_category_id = k.id) > 0
        UNION ALL
        SELECT 'cases_opened_age', x.age, NULL, 0, count(*)::int
          FROM (SELECT a.age FROM mcm.case_file c JOIN case_age a ON a.id = c.id
                 WHERE (c.opened_at {Local} AND (@withPaper OR NOT c.back_entered)
                UNION ALL
                SELECT so.age_group FROM so) x
         GROUP BY x.age
        UNION ALL
        SELECT 'cases_closed_category', k.name, NULL, k.sort_order,
               (count(c.id) + (SELECT count(*) FROM sz WHERE sz.closing_category_id = k.id))::int
          FROM mcm.case_category k
          LEFT JOIN mcm.case_file c ON c.closing_category_id = k.id AND c.status = 'closed' AND (c.closed_at {Local}
                AND (@withPaper OR NOT mcm.from_paper(c.id, NULL, (c.closed_at AT TIME ZONE 'America/Chicago')::date))
         GROUP BY k.id HAVING NOT k.retired OR count(c.id) + (SELECT count(*) FROM sz WHERE sz.closing_category_id = k.id) > 0
        UNION ALL
        SELECT 'cases_closed_age', x.age, NULL, 0, count(*)::int
          FROM (SELECT a.age FROM mcm.case_file c JOIN case_age a ON a.id = c.id
                 WHERE c.status = 'closed' AND (c.closed_at {Local} AND (@withPaper OR NOT mcm.from_paper(c.id, NULL, (c.closed_at AT TIME ZONE 'America/Chicago')::date))
                UNION ALL
                SELECT sz.age_group FROM sz) x
         GROUP BY x.age
        UNION ALL
        SELECT 'opening_vs_closing', o.name, z.name, o.sort_order * 1000 + z.sort_order, count(*)::int
          FROM (SELECT c.opening_category_id, c.closing_category_id FROM mcm.case_file c
                 WHERE c.status = 'closed' AND (c.closed_at {Local} AND (@withPaper OR NOT mcm.from_paper(c.id, NULL, (c.closed_at AT TIME ZONE 'America/Chicago')::date))
                UNION ALL
                SELECT sz.opening_category_id, sz.closing_category_id FROM sz) x
          JOIN mcm.case_category o ON o.id = x.opening_category_id
          JOIN mcm.case_category z ON z.id = x.closing_category_id
         GROUP BY o.name, o.sort_order, z.name, z.sort_order
        UNION ALL
        SELECT 'activities_type', t.name, NULL, t.sort_order, (count(a.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'activity_type' AND sc.key = t.id::text), 0))::int
          FROM mcm.activity_type t
          LEFT JOIN mcm.activity a ON a.type_id = t.id AND (a.occurred_at {Local}
                AND (@withPaper OR NOT mcm.from_paper(a.case_id, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date))
         GROUP BY t.id HAVING NOT t.retired OR count(a.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'activity_type' AND sc.key = t.id::text), 0) > 0
        UNION ALL
        SELECT 'referrals_agency', g.name, NULL, 0, sum(x.n)::int
          FROM (SELECT r.organization_id, 1 AS n FROM mcm.referral r
                 WHERE r.referred_on BETWEEN @from::date AND @to::date AND (@withPaper OR NOT mcm.from_paper(r.case_id, r.inquiry_id, r.referred_on))
                UNION ALL
                SELECT sc.key::uuid, sc.n FROM sc WHERE sc.kind = 'referral_agency') x
          JOIN mcm.organization g ON g.id = x.organization_id
         GROUP BY g.id, g.name
        UNION ALL
        SELECT 'referrals_status', s.status, NULL, s.ord, (count(r.id) + coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'referral_status' AND sc.key = s.status), 0))::int
          FROM (VALUES ('sent', 1), ('accepted', 2), ('declined', 3), ('completed', 4)) s (status, ord)
          LEFT JOIN mcm.referral r ON r.status = s.status AND r.referred_on BETWEEN @from::date AND @to::date
                AND (@withPaper OR NOT mcm.from_paper(r.case_id, r.inquiry_id, r.referred_on))
         GROUP BY s.status, s.ord
        UNION ALL
        -- Tips (RPT-1) aren't a table of their own: received tips are the tip row of inquiries_type,
        -- and tips passed on the passed_to_agency row of activities_type. Repeating a row in a second
        -- table would show a count the first table withholds (RPT-5).
        SELECT 'interpreters_language', l.name, NULL, l.sort_order, sum(x.n)::int
          FROM (SELECT a.interpreter_language_id AS language_id, 1 AS n FROM mcm.activity a
                 WHERE a.interpreter_language_id IS NOT NULL AND (a.occurred_at {Local}
                   AND (@withPaper OR NOT mcm.from_paper(a.case_id, a.inquiry_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date))
                UNION ALL
                SELECT sc.key::uuid, sc.n FROM sc WHERE sc.kind = 'interpreter_language') x
          JOIN mcm.language l ON l.id = x.language_id
         GROUP BY l.id, l.name, l.sort_order
        UNION ALL
        -- RPT-2: tasks with a due date done in the period, on time or late; and those overdue now.
        SELECT 'task_timeliness', w.label, NULL, w.ord,
               (count(t.id) + CASE w.label WHEN 'on_time' THEN coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'task_on_time' AND sc.key = 'task'), 0)
                                           WHEN 'late' THEN coalesce((SELECT sc.n FROM sc WHERE sc.kind = 'task_late' AND sc.key = 'task'), 0) ELSE 0 END)::int
          FROM (VALUES ('on_time', 1), ('late', 2), ('overdue', 3)) w (label, ord)
          LEFT JOIN mcm.task t ON t.due_on IS NOT NULL AND CASE w.label
                   WHEN 'on_time' THEN t.status = 'done' AND (t.completed_at {Local} AND (t.completed_at AT TIME ZONE 'America/Chicago')::date <= t.due_on
                   WHEN 'late' THEN t.status = 'done' AND (t.completed_at {Local} AND (t.completed_at AT TIME ZONE 'America/Chicago')::date > t.due_on
                   ELSE t.status = 'open' AND t.due_on < (now() AT TIME ZONE 'America/Chicago')::date END
                -- A task done in the period goes by the day it was done; one overdue now is live work.
                AND (@withPaper OR t.status = 'open' OR NOT mcm.from_paper(t.case_id, t.inquiry_id, (t.completed_at AT TIME ZONE 'America/Chicago')::date))
         GROUP BY w.label, w.ord
        """;

    // RPT-6: a tag's count is the cases with it or any tag below it, each case once per tag.
    private const string TagSql = """
        WITH RECURSIVE up AS (
            SELECT t.id AS tag_id, t.id AS ancestor_id FROM mcm.tag t
            UNION ALL
            SELECT up.tag_id, p.parent_id FROM up JOIN mcm.tag p ON p.id = up.ancestor_id WHERE p.parent_id IS NOT NULL
        ),
        tagged AS (
            -- At closure: cases closed in the period, with the tags they still had when they closed.
            SELECT ct.case_id, ct.tag_id
              FROM mcm.case_tag ct JOIN mcm.case_file c ON c.id = ct.case_id
             WHERE @mode = 'closure' AND c.status = 'closed' AND (@withPaper OR NOT mcm.from_paper(c.id, NULL, (c.closed_at AT TIME ZONE 'America/Chicago')::date))
               AND (c.closed_at AT TIME ZONE 'America/Chicago')::date BETWEEN @from::date AND @to::date
               AND ct.added_at <= c.closed_at AND (ct.removed_at IS NULL OR ct.removed_at > c.closed_at)
            UNION
            -- Any time: cases open at some time in the period, with every tag applied during the case.
            SELECT ct.case_id, ct.tag_id
              FROM mcm.case_tag ct JOIN mcm.case_file c ON c.id = ct.case_id
             WHERE @mode = 'any'
               AND (c.opened_at AT TIME ZONE 'America/Chicago')::date <= @to::date
               AND (c.closed_at IS NULL OR (c.closed_at AT TIME ZONE 'America/Chicago')::date >= @from::date)
               -- Without paper records, a back-entered case counts only for the time it was open in
               -- the app: from the day it was entered.
               AND (@withPaper OR NOT c.back_entered OR (
                    (c.created_at AT TIME ZONE 'America/Chicago')::date <= @to::date
                    AND (c.closed_at IS NULL OR (c.closed_at AT TIME ZONE 'America/Chicago')::date >= greatest(@from::date, (c.created_at AT TIME ZONE 'America/Chicago')::date))))
            UNION
            -- RET-9: cases reduced to statistics, by month: at closure in the period that holds the
            -- first day of the month it closed; any time when its months overlap the period. Without
            -- paper records, a back-entered one counts any time only from the month it was entered.
            SELECT s.id, unnest(s.closure_tag_ids)
              FROM mcm.case_statistic s
             WHERE @mode = 'closure' AND (@withPaper OR NOT s.closed_from_paper)
               AND s.closed_month BETWEEN @from::date AND @to::date
            UNION
            SELECT s.id, unnest(s.tag_ids)
              FROM mcm.case_statistic s
             WHERE @mode = 'any'
               AND s.opened_month <= @to::date AND s.closed_month >= date_trunc('month', @from::date)::date
               AND (@withPaper OR NOT s.back_entered OR (
                    NOT s.closed_from_paper AND s.entered_month <= @to::date AND s.closed_month >= greatest(date_trunc('month', @from::date)::date, s.entered_month)))
        ),
        counts AS (
            SELECT up.ancestor_id AS tag_id, count(DISTINCT tagged.case_id)::int AS n
              FROM tagged JOIN up ON up.tag_id = tagged.tag_id
             GROUP BY up.ancestor_id
        )
        SELECT t.id AS "TagId", t.parent_id AS "ParentId", mcm.tag_path(t.id) AS "Path",
               (SELECT count(*) FROM up WHERE up.tag_id = t.id)::int AS "Depth",
               coalesce(c.n, 0) AS "Count"
          FROM mcm.tag t LEFT JOIN counts c ON c.tag_id = t.id
         WHERE NOT t.retired OR c.n > 0
         ORDER BY mcm.tag_path(t.id)
        """;

    public async Task<StatisticsData?> GetStatisticsAsync(DateOnly from, DateOnly to, bool includeBackEntered = true, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var min = await MinCountAsync(s, ct);
        if (min is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<StatRow>(s.Command(StatisticsSql,
            new { from = Date(from), to = Date(to), withPaper = includeBackEntered }, ct));
        await s.CommitAsync(ct);
        return new StatisticsData(min.Value, [.. rows.Select(r => new StatCount(r.Table, r.Row, r.Column, r.Sort ?? 0, r.Count))]);
    }

    public async Task<TagCountsData?> GetTagCountsAsync(DateOnly from, DateOnly to, string mode, bool includeBackEntered = true, CancellationToken ct = default)
    {
        if (mode is not (TagReportModes.AtClosure or TagReportModes.AnyTime))
            throw new ArgumentOutOfRangeException(nameof(mode));
        await using var s = await sessions.BeginAsync(ct);
        var min = await MinCountAsync(s, ct);
        if (min is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<TagRow>(s.Command(TagSql,
            new { from = Date(from), to = Date(to), mode, withPaper = includeBackEntered }, ct));
        await s.CommitAsync(ct);
        return new TagCountsData(min.Value, [.. rows.Select(r => new TagCountData(r.TagId, r.ParentId, r.Path, r.Depth, r.Count))]);
    }

    /// <summary>The smallest count shown (RPT-5), or null when the user may not run reports.</summary>
    private static async Task<int?> MinCountAsync(DbSession s, CancellationToken ct)
    {
        var row = await s.Connection.QuerySingleAsync<(bool May, string? Value)>(s.Command("""
            SELECT mcm.can_run_reports(@userId), (SELECT value FROM mcm.setting WHERE name = 'report_min_count')
            """, new { userId = s.UserId }, ct));
        if (!row.May)
            return null;
        return SettingsDal.ReportMinCount(row.Value);
    }

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class StatRow
    {
        public string Table { get; set; } = string.Empty;
        public string Row { get; set; } = string.Empty;
        public string? Column { get; set; }
        public int? Sort { get; set; }
        public int Count { get; set; }
    }

    private sealed class TagRow
    {
        public Guid TagId { get; set; }
        public Guid? ParentId { get; set; }
        public string Path { get; set; } = string.Empty;
        public int Depth { get; set; }
        public int Count { get; set; }
    }
}
