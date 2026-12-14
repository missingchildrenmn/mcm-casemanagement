using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>A tip's cases: who may attach and detach is <c>mcm.can_attach_tip</c>.</summary>
public sealed class TipCaseDal(DbSessionFactory sessions) : ITipCaseDal
{
    public async Task<TipCasesData?> GetAsync(Guid tipId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var inWindow = await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
            SELECT mcm.tip_in_window(i.id) FROM mcm.inquiry i
             WHERE i.id = @tipId AND mcm.can_see_inquiry(@userId, i.id)
            """, new { tipId, userId = s.UserId }, ct));
        if (inWindow is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = (await s.Connection.QueryAsync<Row>(s.Command("""
            SELECT tc.case_id AS "CaseId", c.number AS "Number", c.status AS "Status", u.display_name AS "AttachedByName",
                   tc.attached_at AS "AttachedAt", mcm.can_see_case(@userId, tc.case_id) AS "CanSee",
                   mcm.can_attach_tip(@userId, tc.inquiry_id, tc.case_id) AS "CanDetach"
              FROM mcm.tip_case tc
              JOIN mcm.case_file c ON c.id = tc.case_id
              LEFT JOIN mcm.app_user u ON u.id = tc.attached_by
             WHERE tc.inquiry_id = @tipId
             ORDER BY tc.attached_at, c.number
            """, new { tipId, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        // During the window the intake team attaches to cases it can't see; any of the team may
        // still see the numbers of the cases attached so far and undo them (TIP-7, TIP-8). After
        // that, only the numbers of cases the user may open.
        var shown = rows.Where(r => r.CanSee || (inWindow.Value && r.CanDetach)).ToList();
        return new TipCasesData(tipId, inWindow.Value,
            [.. shown.Select(r => new TipCaseData(r.CaseId, r.Number, r.Status, r.AttachedByName, InquiryDal.Utc(r.AttachedAt), r.CanSee, r.CanDetach))],
            rows.Count - shown.Count);
    }

    public async Task AttachAsync(Guid tipId, Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayAttachAsync(s, tipId, caseId, ct);
        var added = await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.tip_case (inquiry_id, case_id, attached_by)
            VALUES (@tipId, @caseId, @userId)
            ON CONFLICT (inquiry_id, case_id) DO NOTHING
            """, new { tipId, caseId, userId = s.UserId }, ct));
        if (added > 0)
        {
            // TIP-6: the case's assigned case workers and its Directors (not one taking part in
            // it, TEAM-11) get an alert, linked to the tip and saying nothing of it.
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
                SELECT u.id, 'new_tip', 'inquiry', @tipId
                  FROM mcm.app_user u
                 WHERE u.status = 'active' AND u.id IS DISTINCT FROM @userId
                   AND (EXISTS (SELECT 1 FROM mcm.case_assignment a WHERE a.case_id = @caseId AND a.user_id = u.id AND a.ended_at IS NULL)
                        OR (mcm.user_has_role(u.id, 'director') AND NOT mcm.is_case_participant(u.id, @caseId)))
                   AND mcm.can_see_inquiry(u.id, @tipId)
                """, new { tipId, caseId, userId = s.UserId }, ct));
            // And a task for the lead to review it, on the tip so it is seen with it.
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.task (title, owner_user_id, priority, status, inquiry_id, created_by_user)
                SELECT @reviewTitle, a.user_id, 'high', 'open', @tipId, @userId
                  FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                 WHERE a.case_id = @caseId AND a.is_lead AND a.ended_at IS NULL AND u.status = 'active'
                   AND mcm.can_see_inquiry(a.user_id, @tipId)
                   AND NOT EXISTS (SELECT 1 FROM mcm.task k WHERE k.inquiry_id = @tipId AND k.owner_user_id = a.user_id
                                                              AND k.title = @reviewTitle AND k.status = 'open')
                """, new { tipId, caseId, userId = s.UserId, reviewTitle = ReviewTitle }, ct));
        }
        await s.CommitAsync(ct);
    }

    public async Task DetachAsync(Guid tipId, Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayAttachAsync(s, tipId, caseId, ct);
        var removed = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.tip_case WHERE inquiry_id = @tipId AND case_id = @caseId", new { tipId, caseId }, ct));
        if (removed == 0)
            throw new RecordNotFoundException("The tip isn't attached to that case.");
        // Whoever the detach takes the tip away from is no longer asked to review it: their open
        // review task is cancelled and their new-tip alert put aside.
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.task
               SET status = 'cancelled', completed_at = now(), completed_by = @userId,
                   completion_note = 'The tip was detached from the case.'
             WHERE inquiry_id = @tipId AND title = @reviewTitle AND status = 'open'
               AND NOT mcm.can_see_inquiry(owner_user_id, @tipId)
            """, new { tipId, userId = s.UserId, reviewTitle = ReviewTitle }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.alert SET read_at = now()
             WHERE kind = 'new_tip' AND record_id = @tipId AND read_at IS NULL
               AND NOT mcm.can_see_inquiry(user_id, @tipId)
            """, new { tipId }, ct));
        await s.CommitAsync(ct);
    }

    private const string ReviewTitle = "Review a new tip on your case";

    private static async Task EnsureMayAttachAsync(DbSession s, Guid tipId, Guid caseId, CancellationToken ct)
    {
        var state = await s.Connection.QuerySingleOrDefaultAsync<StateRow>(s.Command("""
            SELECT (t.code = 'tip') AS "IsTip", EXISTS (SELECT 1 FROM mcm.case_file c WHERE c.id = @caseId) AS "CaseExists",
                   mcm.can_attach_tip(@userId, i.id, @caseId) AS "May", mcm.tip_in_window(i.id) AS "InWindow"
              FROM mcm.inquiry i JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE i.id = @tipId AND mcm.can_see_inquiry(@userId, i.id)
             FOR UPDATE OF i
            """, new { tipId, caseId, userId = s.UserId }, ct))
            ?? throw new RecordNotFoundException("This tip doesn't exist, or you can't see it.");
        if (!state.IsTip)
            throw new ChangeRefusedException("Only a tip is attached to a case. Change the inquiry's type to tip first.");
        if (!state.CaseExists)
            throw new RecordNotFoundException("That case doesn't exist.");
        if (!state.May)
            throw new ChangeRefusedException(state.InWindow
                ? "You can't attach this tip to that case, or detach it from it. Ask a Director."
                : "After a tip's intake window, only a case worker with edit access to the case, or a Director, can attach it or detach it.");
    }

    private sealed class Row
    {
        public Guid CaseId { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string? AttachedByName { get; set; }
        public DateTime AttachedAt { get; set; }
        public bool CanSee { get; set; }
        public bool CanDetach { get; set; }
    }

    private sealed class StateRow
    {
        public bool IsTip { get; set; }
        public bool CaseExists { get; set; }
        public bool May { get; set; }
        public bool InWindow { get; set; }
    }
}
