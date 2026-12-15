using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class CaseStatusDal(DbSessionFactory sessions) : ICaseStatusDal
{
    /// <summary>A Director who may manage the case: not one who takes part in it (TEAM-11).</summary>
    private const string ManagesSql = "mcm.user_has_role(@userId, 'director') AND mcm.can_see_case(@userId, @caseId) AND NOT mcm.is_case_participant(@userId, @caseId)";

    public async Task<CaseStatusDetailsData?> GetAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var flags = await s.Connection.QuerySingleOrDefaultAsync<FlagsRow>(s.Command($"""
            SELECT c.status AS "Status",
                   coalesce((SELECT lower(btrim(value)) <> 'false' FROM mcm.setting WHERE name = 'closure_needs_approval'), true) AS "NeedsApproval",
                   {ManagesSql} AS "Manages",
                   mcm.user_has_role(@userId, 'intake') AND mcm.can_edit_case(@userId, @caseId) AS "Edits"
              FROM mcm.case_file c
             WHERE c.id = @caseId AND mcm.can_see_case(@userId, c.id)
            """, new { caseId, userId = s.UserId }, ct));
        if (flags is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var tags = await s.Connection.QueryAsync<TagRow>(s.Command("""
            SELECT ct.id AS "Id", ct.tag_id AS "TagId", mcm.tag_path(ct.tag_id) AS "Path", t.definition AS "Definition",
                   ct.added_at AS "AddedAt", a.display_name AS "AddedBy", ct.removed_at AS "RemovedAt", r.display_name AS "RemovedBy"
              FROM mcm.case_tag ct
              JOIN mcm.tag t ON t.id = ct.tag_id
              LEFT JOIN mcm.app_user a ON a.id = ct.added_by
              LEFT JOIN mcm.app_user r ON r.id = ct.removed_by
             WHERE ct.case_id = @caseId
             ORDER BY ct.removed_at IS NOT NULL, mcm.tag_path(ct.tag_id), ct.added_at
            """, new { caseId }, ct));
        var changes = await s.Connection.QueryAsync<CategoryChangeRow>(s.Command("""
            SELECT f.name AS "FromCategory", t.name AS "ToCategory", x.reason AS "Reason", x.changed_at AS "ChangedAt", u.display_name AS "ChangedBy"
              FROM mcm.case_category_change x
              JOIN mcm.case_category f ON f.id = x.from_category_id
              JOIN mcm.case_category t ON t.id = x.to_category_id
              LEFT JOIN mcm.app_user u ON u.id = x.changed_by
             WHERE x.case_id = @caseId
             ORDER BY x.changed_at, x.id
            """, new { caseId }, ct));
        var requests = await s.Connection.QueryAsync<RequestRow>(s.Command("""
            SELECT q.id AS "Id", q.requested_at AS "RequestedAt", a.display_name AS "RequestedBy", q.reason AS "Reason",
                   q.closing_category_id AS "ClosingCategoryId", k.name AS "ClosingCategory", q.decision AS "Decision",
                   q.decided_at AS "DecidedAt", d.display_name AS "DecidedBy", q.decision_note AS "DecisionNote"
              FROM mcm.case_closure_request q
              JOIN mcm.case_category k ON k.id = q.closing_category_id
              LEFT JOIN mcm.app_user a ON a.id = q.requested_by
              LEFT JOIN mcm.app_user d ON d.id = q.decided_by
             WHERE q.case_id = @caseId
             ORDER BY q.decision IS NOT NULL, q.requested_at DESC
            """, new { caseId }, ct));
        await s.CommitAsync(ct);
        return new CaseStatusDetailsData(
            [.. tags.Select(t => new CaseTagData(t.Id, t.TagId, t.Path, t.Definition, t.AddedAt, t.AddedBy, t.RemovedAt, t.RemovedBy))],
            [.. changes.Select(c => new CategoryChangeData(c.FromCategory, c.ToCategory, c.Reason, c.ChangedAt, c.ChangedBy))],
            [.. requests.Select(r => new ClosureRequestSummaryData(r.Id, r.RequestedAt, r.RequestedBy, r.Reason, r.ClosingCategoryId,
                r.ClosingCategory, r.Decision, r.DecidedAt, r.DecidedBy, r.DecisionNote))],
            flags.NeedsApproval,
            flags.Manages && flags.Status == "open",
            flags.Status == "closed" && (flags.Manages || flags.Edits));
    }

    public async Task ChangeCategoryAsync(Guid caseId, Guid toCategoryId, string reason, CancellationToken ct = default)
    {
        var why = Trim(reason) ?? throw new ChangeRefusedException("Give the reason for the change (CASE-14).");
        await using var s = await sessions.BeginAsync(ct);
        var c = await LockForEditAsync(s, caseId, ct);
        if (c.Status != "open")
            throw new ChangeRefusedException("The category changes only while the case is open (CASE-14).");
        if (c.CurrentCategoryId == toCategoryId)
            throw new ChangeRefusedException("That is already the case's category.");
        await EnsureCategoryAsync(s, toCategoryId, ct);
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_category_change (case_id, from_category_id, to_category_id, reason, changed_by)
            VALUES (@caseId, @from, @toCategoryId, @why, @userId)
            """, new { caseId, from = c.CurrentCategoryId, toCategoryId, why, userId = s.UserId }, ct));
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.case_file SET current_category_id = @toCategoryId WHERE id = @caseId", new { caseId, toCategoryId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task AddTagAsync(Guid caseId, Guid tagId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureOpenAsync(await LockForEditAsync(s, caseId, ct));
        // Users pick from the list; a retired tag (or one under a retired tag) isn't offered (CASE-17).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.tag t
                                LEFT JOIN mcm.tag p ON p.id = t.parent_id
                                LEFT JOIN mcm.tag g ON g.id = p.parent_id
                                WHERE t.id = @tagId AND NOT t.retired AND NOT coalesce(p.retired, false) AND NOT coalesce(g.retired, false))
                """, new { tagId }, ct)))
            throw new ChangeRefusedException("That tag isn't in use any more.");
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_tag (case_id, tag_id, added_by)
            VALUES (@caseId, @tagId, @userId)
            ON CONFLICT (case_id, tag_id) WHERE removed_at IS NULL DO NOTHING
            """, new { caseId, tagId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task RemoveTagAsync(Guid caseId, Guid tagId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureOpenAsync(await LockForEditAsync(s, caseId, ct));
        await RemoveTagsAsync(s, caseId, [tagId], ct);
        await s.CommitAsync(ct);
    }

    public async Task<ClosureResult> RequestClosureAsync(ClosureRequestData request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = Trim(request.Reason) ?? throw new ChangeRefusedException("Give the reason for closing the case.");
        await using var s = await sessions.BeginAsync(ct);
        var c = await LockForEditAsync(s, request.CaseId, ct);
        if (c.Status != "open")
            throw new ChangeRefusedException("The case is already closed.");
        // The closing category may be retired since the case opened only if it is the current one.
        if (request.ClosingCategoryId != c.CurrentCategoryId)
            await EnsureCategoryAsync(s, request.ClosingCategoryId, ct);
        // HIST-1: a Director can record the closure written on a back-entered case's paper file, on
        // its paper date, as long as it hasn't closed in the app; otherwise it closes like any case.
        DateTimeOffset? closedAt = null;
        if (request.ClosedOn is { } closedOn)
        {
            var paper = await s.Connection.QuerySingleAsync<(bool Allowed, DateTime OpenedAt)>(s.Command($"""
                SELECT c.back_entered AND ({ManagesSql})
                       AND NOT EXISTS (SELECT 1 FROM mcm.case_status_history h WHERE h.case_id = c.id AND h.to_status = 'closed'),
                       c.opened_at
                  FROM mcm.case_file c WHERE c.id = @caseId
                """, new { caseId = request.CaseId, userId = s.UserId }, ct));
            if (!paper.Allowed)
                throw new ChangeRefusedException("Only a Director records the closure on a paper file, for a case entered from the paper files that hasn't closed since.");
            if (closedOn > McmTime.LocalDate(DateTimeOffset.UtcNow))
                throw new ChangeRefusedException("The day the case closed can't be in the future.");
            if (closedOn < McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(paper.OpenedAt, DateTimeKind.Utc))))
                throw new ChangeRefusedException("The day the case closed can't be before the day it opened.");
            closedAt = BackEntryDal.PaperTime(closedOn);
        }
        var closeNow = closedAt is not null || await s.Connection.ExecuteScalarAsync<bool>(s.Command($"""
            SELECT NOT coalesce((SELECT lower(btrim(value)) <> 'false' FROM mcm.setting WHERE name = 'closure_needs_approval'), true)
                OR ({ManagesSql})
            """, new { caseId = request.CaseId, userId = s.UserId }, ct));
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.case_closure_request WHERE case_id = @CaseId AND decision IS NULL)", request, ct)))
        {
            // A request still waiting: replaced when this one closes the case (approval turned off
            // since, or a Director closing), otherwise it stands.
            if (!closeNow)
                throw new ChangeRefusedException("A closure request is already waiting for a Director.");
            await s.Connection.ExecuteAsync(s.Command("""
                UPDATE mcm.case_closure_request
                   SET decision = 'declined', decided_by = @userId, decided_at = now(), decision_note = 'Replaced by a later closure.'
                 WHERE case_id = @CaseId AND decision IS NULL
                """, new { request.CaseId, userId = s.UserId }, ct));
            await ClearClosureAlertsAsync(s, request.CaseId, ct);
        }
        var removeTagIds = request.RemoveTagIds.Distinct().ToArray();
        var requestId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.case_closure_request (case_id, requested_by, reason, closing_category_id, remove_tag_ids, decision, decided_by, decided_at)
            VALUES (@CaseId, @userId, @reason, @ClosingCategoryId, @removeTagIds,
                    CASE WHEN @closeNow THEN 'approved' END, CASE WHEN @closeNow THEN @userId END, CASE WHEN @closeNow THEN now() END)
            RETURNING id
            """, new { request.CaseId, request.ClosingCategoryId, reason, removeTagIds, closeNow, userId = s.UserId }, ct));
        if (closeNow)
            await CloseAsync(s, request.CaseId, request.ClosingCategoryId, reason, removeTagIds, ct, closedAt);
        else
            // Only the Directors who may decide it: not one who takes part in the case (TEAM-11).
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
                SELECT u.id, 'closure_request', 'case', @caseId
                  FROM mcm.app_user u
                 JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = 'director'
                 WHERE u.status = 'active'
                   AND mcm.can_see_case(u.id, @caseId) AND NOT mcm.is_case_participant(u.id, @caseId)
                """, new { caseId = request.CaseId }, ct));
        await s.CommitAsync(ct);
        return new ClosureResult(requestId, closeNow);
    }

    public async Task DecideClosureAsync(Guid caseId, Guid requestId, bool approve, string? note, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {ManagesSql}", new { caseId, userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only a Director decides a closure request (CASE-7).");
        var status = await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
            "SELECT status FROM mcm.case_file WHERE id = @caseId FOR UPDATE", new { caseId }, ct))
            ?? throw new RecordNotFoundException("That case doesn't exist.");
        var pending = await s.Connection.QuerySingleOrDefaultAsync<PendingRow>(s.Command("""
            SELECT closing_category_id AS "ClosingCategoryId", reason AS "Reason", remove_tag_ids AS "RemoveTagIds"
              FROM mcm.case_closure_request WHERE id = @requestId AND case_id = @caseId AND decision IS NULL
            """, new { requestId, caseId }, ct))
            ?? throw new ChangeRefusedException("That request has already been decided.");
        if (!approve && Trim(note) is null)
            throw new ChangeRefusedException("Say why the request is declined.");
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.case_closure_request
               SET decision = @decision, decided_by = @userId, decided_at = now(), decision_note = @note
             WHERE id = @requestId
            """, new { requestId, decision = approve ? ClosureDecisions.Approved : ClosureDecisions.Declined, note = Trim(note), userId = s.UserId }, ct));
        if (approve)
        {
            if (status != "open")
                throw new ChangeRefusedException("The case is already closed.");
            await CloseAsync(s, caseId, pending.ClosingCategoryId, pending.Reason, pending.RemoveTagIds, ct);
        }
        await ClearClosureAlertsAsync(s, caseId, ct);
        await s.CommitAsync(ct);
    }

    public async Task ReopenAsync(Guid caseId, string reason, CancellationToken ct = default)
    {
        var why = Trim(reason) ?? throw new ChangeRefusedException("Give the reason for reopening the case (CASE-7).");
        await using var s = await sessions.BeginAsync(ct);
        // A Director, or a member of the intake team with edit access (case workers hold intake too).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"""
                SELECT ({ManagesSql}) OR (mcm.user_has_role(@userId, 'intake') AND mcm.can_edit_case(@userId, @caseId))
                """, new { caseId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't reopen it.");
        var status = await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
            "SELECT status FROM mcm.case_file WHERE id = @caseId FOR UPDATE", new { caseId }, ct))
            ?? throw new RecordNotFoundException("That case doesn't exist.");
        if (status != "closed")
            throw new ChangeRefusedException("The case is already open.");
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.case_file
               SET status = 'open', closed_at = NULL, closing_category_id = NULL, closure_reason = NULL
             WHERE id = @caseId
            """, new { caseId }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_by)
            VALUES (@caseId, 'closed', 'open', @why, @userId)
            """, new { caseId, why, userId = s.UserId }, ct));
        await CaseTaskTemplates.CreateAsync(s, caseId, CaseTaskTemplates.Reopened, ct);
        await s.CommitAsync(ct);
    }

    // --- Helpers ---

    /// <summary>Closes the case, removing the tags unticked at the closure review (CASE-23).</summary>
    /// <param name="closedAt">For a back-entered case (HIST-1): when its paper file says it closed.
    /// It closes then, with no closing tasks (CASE-10): those were done on paper. Publicity still
    /// recorded as running gets its take-down tasks as on any closure.</param>
    private static async Task CloseAsync(DbSession s, Guid caseId, Guid closingCategoryId, string reason, Guid[] removeTagIds, CancellationToken ct,
        DateTimeOffset? closedAt = null)
    {
        await RemoveTagsAsync(s, caseId, removeTagIds, ct);
        // Running flyers, alerts and posts are taken down, and search assistance stopped (CASE-30).
        await ConsentChecks.CreateTakeDownTasksAsync(s, caseId, null, "The case was closed (CASE-30).", ct);
        var at = closedAt?.UtcDateTime;
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.case_file
               SET status = 'closed', closed_at = coalesce(@at, now()), closing_category_id = @closingCategoryId, closure_reason = @reason
             WHERE id = @caseId
            """, new { caseId, closingCategoryId, reason, at }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_at, changed_by)
            VALUES (@caseId, 'open', 'closed', @reason, coalesce(@at, now()), @userId)
            """, new { caseId, reason, at, userId = s.UserId }, ct));
        if (closedAt is null)
            await CaseTaskTemplates.CreateAsync(s, caseId, CaseTaskTemplates.Closed, ct);
    }

    /// <summary>Once a request is decided, the other Directors' alerts about it are done with.</summary>
    private static Task ClearClosureAlertsAsync(DbSession s, Guid caseId, CancellationToken ct)
        => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.alert SET read_at = now()
             WHERE kind = 'closure_request' AND record_type = 'case' AND record_id = @caseId AND read_at IS NULL
            """, new { caseId }, ct));

    private static async Task RemoveTagsAsync(DbSession s, Guid caseId, IReadOnlyList<Guid> tagIds, CancellationToken ct)
    {
        if (tagIds.Count == 0)
            return;
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.case_tag SET removed_at = now(), removed_by = @userId
             WHERE case_id = @caseId AND tag_id = ANY(@tagIds) AND removed_at IS NULL
            """, new { caseId, tagIds = tagIds.ToArray(), userId = s.UserId }, ct));
    }

    /// <summary>The tags reviewed at closure stay as they were until the case reopens (CASE-23).</summary>
    private static Task EnsureOpenAsync(CaseRow c)
        => c.Status == "open" ? Task.CompletedTask : throw new ChangeRefusedException("The tags change only while the case is open.");

    private static async Task EnsureCategoryAsync(DbSession s, Guid categoryId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.case_category WHERE id = @categoryId AND NOT retired)", new { categoryId }, ct)))
            throw new ChangeRefusedException("Choose a category from the list.");
    }

    /// <summary>Edit access, then the case row locked so its changes happen one at a time.</summary>
    private static async Task<CaseRow> LockForEditAsync(DbSession s, Guid caseId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_case(@userId, @caseId)", new { userId = s.UserId, caseId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
        return await s.Connection.QuerySingleAsync<CaseRow>(s.Command("""
            SELECT status AS "Status", current_category_id AS "CurrentCategoryId" FROM mcm.case_file WHERE id = @caseId FOR UPDATE
            """, new { caseId }, ct));
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class FlagsRow
    {
        public string Status { get; set; } = string.Empty;
        public bool NeedsApproval { get; set; }
        public bool Manages { get; set; }
        public bool Edits { get; set; }
    }

    private sealed class CaseRow
    {
        public string Status { get; set; } = string.Empty;
        public Guid CurrentCategoryId { get; set; }
    }

    private sealed class PendingRow
    {
        public Guid ClosingCategoryId { get; set; }
        public string Reason { get; set; } = string.Empty;
        public Guid[] RemoveTagIds { get; set; } = [];
    }

    private sealed class TagRow
    {
        public Guid Id { get; set; }
        public Guid TagId { get; set; }
        public string Path { get; set; } = string.Empty;
        public string? Definition { get; set; }
        public DateTime AddedAt { get; set; }
        public string? AddedBy { get; set; }
        public DateTime? RemovedAt { get; set; }
        public string? RemovedBy { get; set; }
    }

    private sealed class CategoryChangeRow
    {
        public string FromCategory { get; set; } = string.Empty;
        public string ToCategory { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public DateTime ChangedAt { get; set; }
        public string? ChangedBy { get; set; }
    }

    private sealed class RequestRow
    {
        public Guid Id { get; set; }
        public DateTime RequestedAt { get; set; }
        public string? RequestedBy { get; set; }
        public string Reason { get; set; } = string.Empty;
        public Guid ClosingCategoryId { get; set; }
        public string ClosingCategory { get; set; } = string.Empty;
        public string? Decision { get; set; }
        public DateTime? DecidedAt { get; set; }
        public string? DecidedBy { get; set; }
        public string? DecisionNote { get; set; }
    }
}
