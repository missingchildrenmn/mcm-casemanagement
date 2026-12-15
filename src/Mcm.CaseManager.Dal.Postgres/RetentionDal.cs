using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Retention periods, the retention review and legal holds (RET-1, RET-2, RET-4, RET-7). The
/// records past their period come from the <c>mcm.retention_record</c> view, which the destruction
/// procedure checks again.
/// </summary>
public sealed class RetentionDal(DbSessionFactory sessions) : IRetentionDal
{
    // Every record's label, as the review and the holds show it.
    private const string LabelSql = """
        CASE {0}
            WHEN 'case' THEN (SELECT 'Case ' || c.number FROM mcm.case_file c WHERE c.id = {1})
            WHEN 'inquiry' THEN (SELECT CASE WHEN t.code = 'tip' THEN 'Tip ' ELSE 'Inquiry ' END || i.number
                                   FROM mcm.inquiry i JOIN mcm.inquiry_type t ON t.id = i.type_id WHERE i.id = {1})
            WHEN 'tip' THEN (SELECT 'Tip ' || i.number FROM mcm.inquiry i WHERE i.id = {1})
            ELSE mcm.team_record_label({0}, {1})
        END
        """;

    private const string VisibleSql = """
        CASE {0}
            WHEN 'case' THEN mcm.can_see_case(@me, {1})
            WHEN 'inquiry' THEN mcm.can_see_inquiry(@me, {1})
            WHEN 'tip' THEN mcm.can_see_inquiry(@me, {1})
            -- A Director's own team records are reviewed by another Director, training included
            -- (which the person may otherwise read: TEAM-14).
            ELSE mcm.can_see_team_record(@me, {0}, {1})
                 AND mcm.team_record_person({0}, {1}) IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @me)
        END
        """;

    public async Task<IReadOnlyList<RetentionPeriodData>?> GetPolicyAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@me, 'administrator') OR mcm.user_has_role(@me, 'director')", new { me = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = (await s.Connection.QueryAsync<PeriodRow>(s.Command("""
            SELECT * FROM (
            SELECT k.kind AS "RecordKind", NULL::uuid AS "ClosingCategoryId", NULL::text AS "CategoryName", false AS "CategoryRetired",
                   p.years AS "Years", coalesce(p.action, CASE WHEN k.kind = 'case' THEN 'statistics' ELSE 'destroy' END) AS "Action",
                   k.ord AS "Ord", 0 AS "Sort"
              FROM unnest(@kinds::text[]) WITH ORDINALITY k (kind, ord)
              LEFT JOIN mcm.retention_policy p ON p.record_kind = k.kind AND p.closing_category_id IS NULL
            UNION ALL
            SELECT 'case', c.id, c.name, c.retired, p.years, 'statistics', 1, c.sort_order
              FROM mcm.case_category c
              LEFT JOIN mcm.retention_policy p ON p.record_kind = 'case' AND p.closing_category_id = c.id
             WHERE NOT c.retired OR p.years IS NOT NULL
            ) x
             ORDER BY "Ord", "ClosingCategoryId" IS NOT NULL, "Sort", "CategoryName"
            """, new { kinds = RetentionKinds.All.ToArray() }, ct))).ToList();
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new RetentionPeriodData(r.RecordKind, r.ClosingCategoryId, r.CategoryName, r.CategoryRetired, r.Years, r.Action))];
    }

    public async Task SavePolicyAsync(IReadOnlyList<RetentionPeriodData> periods, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@me, 'administrator')", new { me = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the Administrator sets the retention periods.");
        foreach (var p in periods)
        {
            if (!RetentionKinds.All.Contains(p.RecordKind))
                throw new ChangeRefusedException("Choose a kind of record from the list.");
            if (p.ClosingCategoryId is not null && p.RecordKind != RetentionKinds.Case)
                throw new ChangeRefusedException("Only closed cases have a period for each closing category.");
            if (p.Years is < 1 or > RetentionKinds.MaxYears)
                throw new ChangeRefusedException($"A period is from 1 to {RetentionKinds.MaxYears} years.");
            // RET-8: closed cases are always reduced to statistics.
            var action = p.RecordKind == RetentionKinds.Case ? RetentionKinds.Statistics : p.Action;
            if (action is not (RetentionKinds.Destroy or RetentionKinds.Statistics))
                throw new ChangeRefusedException("Choose destroy or reduce to statistics.");
            if (p.Years is null && p.ClosingCategoryId is not null)
            {
                // A closing category with no period of its own follows the period for all closed cases.
                await s.Connection.ExecuteAsync(s.Command("""
                    DELETE FROM mcm.retention_policy WHERE record_kind = 'case' AND closing_category_id = @category
                    """, new { category = p.ClosingCategoryId }, ct));
                continue;
            }
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.retention_policy (record_kind, closing_category_id, years, action)
                VALUES (@kind, @category, @years, @action)
                ON CONFLICT (record_kind, closing_category_id) DO UPDATE SET years = EXCLUDED.years, action = EXCLUDED.action
                """, new { kind = p.RecordKind, category = p.ClosingCategoryId, years = p.Years, action }, ct));
        }
        await s.CommitAsync(ct);
    }

    public async Task<RetentionReviewData?> GetReviewAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await IsDirectorAsync(s, ct))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var args = new { me = s.UserId };
        var due = (await s.Connection.QueryAsync<DueRow>(s.Command($"""
            SELECT r.record_kind AS "RecordKind", r.record_id AS "RecordId", {string.Format(LabelSql, "r.record_kind", "r.record_id")} AS "Label",
                   r.person_id AS "PersonId", r.clock_on AS "ClockOn", r.due_on AS "DueOn", r.action AS "Action",
                   r.automatic_hold AS "AutomaticHold", r.legal_hold_id AS "LegalHoldId", r.legal_hold_reason AS "LegalHoldReason",
                   {string.Format(VisibleSql, "r.record_kind", "r.record_id")} AS "Visible",
                   -- RET-5: a case's files that a record not going with the case also links.
                   CASE WHEN r.record_kind = 'case' THEN (
                       SELECT count(DISTINCT l.document_id)::int FROM mcm.document_link l
                        WHERE (l.case_id = r.record_id OR l.inquiry_id IN (SELECT mcm.case_inquiries(r.record_id)))
                          AND EXISTS (SELECT 1 FROM mcm.document_link o
                                       WHERE o.document_id = l.document_id
                                         AND o.case_id IS DISTINCT FROM r.record_id
                                         AND (o.inquiry_id IS NULL OR o.inquiry_id NOT IN (SELECT mcm.case_inquiries(r.record_id)))
                                         AND (o.team_record_id IS NULL OR o.team_record_id NOT IN (
                                                  SELECT id FROM mcm.consent WHERE case_id = r.record_id
                                                  UNION SELECT id FROM mcm.publicity WHERE case_id = r.record_id
                                                  UNION SELECT id FROM mcm.background_finding WHERE case_id = r.record_id))))
                   ELSE 0 END AS "FilesKept"
              FROM mcm.retention_record r
             WHERE r.is_due
             ORDER BY r.due_on, r.record_kind, r.record_id
            """, args, ct))).ToList();
        var holds = (await s.Connection.QueryAsync<HoldRow>(s.Command($"""
            SELECT h.id AS "Id", h.record_kind AS "RecordKind", h.record_id AS "RecordId",
                   {string.Format(LabelSql, "h.record_kind", "h.record_id")} AS "Label",
                   CASE WHEN h.record_kind IN ('case', 'inquiry') THEN NULL ELSE mcm.team_record_person(h.record_kind, h.record_id) END AS "PersonId",
                   h.reason AS "Reason", h.placed_at AS "PlacedAt", u.display_name AS "PlacedBy",
                   {string.Format(VisibleSql, "h.record_kind", "h.record_id")} AS "Visible"
              FROM mcm.legal_hold h
              JOIN mcm.app_user u ON u.id = h.placed_by
             WHERE h.released_at IS NULL
             ORDER BY h.placed_at, h.id
            """, args, ct))).ToList();
        await s.CommitAsync(ct);
        return new RetentionReviewData(
            [.. due.Where(d => d.Visible).Select(d => new RetentionDueData(d.RecordKind, d.RecordId, d.Label ?? "(no label)", d.PersonId,
                d.ClockOn, d.DueOn, d.Action, d.AutomaticHold, d.LegalHoldId, d.LegalHoldReason, d.FilesKept))],
            [.. holds.Where(h => h.Visible).Select(h => new LegalHoldData(h.Id, h.RecordKind, h.RecordId, h.Label ?? "(no label)", h.PersonId,
                h.Reason, InquiryDal.Utc(h.PlacedAt), h.PlacedBy))],
            due.Count(d => !d.Visible), holds.Count(h => !h.Visible));
    }

    public async Task PlaceHoldAsync(Guid recordId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ChangeRefusedException("Say why the record is held.");
        if (reason.Trim().Length > MaxReason)
            throw new ChangeRefusedException($"Keep the reason to {MaxReason} characters.");
        await using var s = await sessions.BeginAsync(ct);
        if (!await IsDirectorAsync(s, ct))
            throw new ChangeRefusedException("Only a Director places a legal hold.");
        var kind = await s.Connection.ExecuteScalarAsync<string?>(s.Command("""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @recordId) THEN 'case'
                        WHEN EXISTS (SELECT 1 FROM mcm.inquiry WHERE id = @recordId) THEN 'inquiry'
                        WHEN EXISTS (SELECT 1 FROM mcm.person_screening WHERE id = @recordId) THEN 'screening'
                        WHEN EXISTS (SELECT 1 FROM mcm.person_reference WHERE id = @recordId) THEN 'reference'
                        WHEN EXISTS (SELECT 1 FROM mcm.person_incident WHERE id = @recordId) THEN 'incident'
                        WHEN EXISTS (SELECT 1 FROM mcm.person_training WHERE id = @recordId) THEN 'training' END
            """, new { recordId }, ct));
        if (kind is null || !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                $"SELECT {string.Format(VisibleSql, "@kind", "@recordId")}", new { me = s.UserId, kind, recordId }, ct)))
            throw new RecordNotFoundException("This record doesn't exist, or you can't see it.");
        // Two Directors holding the same record at once: the second is told, not shown a database error.
        if (await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.legal_hold (record_kind, record_id, reason, placed_by) VALUES (@kind, @recordId, @reason, @me)
                ON CONFLICT (record_id) WHERE released_at IS NULL DO NOTHING
                """, new { kind, recordId, reason = reason.Trim(), me = s.UserId }, ct)) == 0)
            throw new ChangeRefusedException("This record is already on legal hold.");
        await s.CommitAsync(ct);
    }

    public async Task ReleaseHoldAsync(Guid holdId, string? reason, CancellationToken ct = default)
    {
        if (reason is not null && reason.Trim().Length > MaxReason)
            throw new ChangeRefusedException($"Keep the reason to {MaxReason} characters.");
        await using var s = await sessions.BeginAsync(ct);
        if (!await IsDirectorAsync(s, ct))
            throw new ChangeRefusedException("Only a Director releases a legal hold.");
        var h = (await s.Connection.QueryAsync<HoldKey>(s.Command("""
            SELECT record_kind AS "Kind", record_id AS "RecordId" FROM mcm.legal_hold WHERE id = @holdId AND released_at IS NULL FOR UPDATE
            """, new { holdId }, ct))).FirstOrDefault();
        if (h is null || !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                $"SELECT {string.Format(VisibleSql, "@kind", "@recordId")}", new { me = s.UserId, kind = h.Kind, recordId = h.RecordId }, ct)))
            throw new RecordNotFoundException("This hold doesn't exist, has been released, or is on a record you can't see.");
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.legal_hold SET released_at = now(), released_by = @me, release_reason = @reason WHERE id = @holdId
            """, new { holdId, me = s.UserId, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim() }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<int> ReduceCasesAsync(IReadOnlyList<Guid> caseIds, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        int reduced;
        try
        {
            // mcm.reduce_cases checks everything again and refuses the lot if any case may not go.
            reduced = await s.Connection.ExecuteScalarAsync<int>(s.Command(
                "SELECT mcm.reduce_cases(@ids)", new { ids = caseIds.ToArray() }, ct));
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState is Npgsql.PostgresErrorCodes.CheckViolation
                                                       or Npgsql.PostgresErrorCodes.InsufficientPrivilege
                                                       or Npgsql.PostgresErrorCodes.NoDataFound
                                                       or Npgsql.PostgresErrorCodes.DataCorrupted)
        {
            throw new ChangeRefusedException(ex.MessageText);
        }
        await s.CommitAsync(ct);
        return reduced;
    }

    private const int MaxReason = 2000;

    private sealed record HoldKey(string Kind, Guid RecordId);

    private static Task<bool> IsDirectorAsync(DbSession s, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@me, 'director')", new { me = s.UserId }, ct));

    private sealed record PeriodRow(string RecordKind, Guid? ClosingCategoryId, string? CategoryName, bool CategoryRetired, int? Years, string Action, long Ord, int Sort);

    private sealed record DueRow(string RecordKind, Guid RecordId, string? Label, Guid? PersonId, DateOnly ClockOn, DateOnly DueOn, string Action,
        string? AutomaticHold, Guid? LegalHoldId, string? LegalHoldReason, bool Visible, int FilesKept);

    private sealed record HoldRow(Guid Id, string RecordKind, Guid RecordId, string? Label, Guid? PersonId, string Reason, DateTime PlacedAt,
        string PlacedBy, bool Visible);
}
