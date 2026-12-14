using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Tasks are read and changed only through <c>mcm.can_see_task</c> and <c>mcm.can_edit_task</c>.</summary>
public sealed class TaskDal(DbSessionFactory sessions) : ITaskDal
{
    /// <summary>The name or number of a task's or link's record, given person, inquiry and case id columns.</summary>
    internal static string RecordLabelSql(string person, string inquiry, string @case) => $"""
        CASE WHEN {person} IS NOT NULL THEN (SELECT concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) FROM mcm.person p WHERE p.id = {person})
             WHEN {inquiry} IS NOT NULL THEN (SELECT q.number FROM mcm.inquiry q WHERE q.id = {inquiry})
             WHEN {@case} IS NOT NULL THEN (SELECT c.number FROM mcm.case_file c WHERE c.id = {@case}) END
        """;

    /// <summary>"Referral to (organization)", for a follow-up task (REF-2).</summary>
    internal static string ReferralLabelSql(string referral) => $"""
        (SELECT 'Referral to ' || g.name FROM mcm.referral r JOIN mcm.organization g ON g.id = r.organization_id WHERE r.id = {referral})
        """;

    private static readonly string ListColumns = $"""
        t.id AS "Id", t.title AS "Title", t.owner_user_id AS "OwnerUserId", o.display_name AS "OwnerName",
        t.due_on AS "DueOn", t.priority AS "Priority", t.status AS "Status",
        t.person_id AS "PersonId", t.inquiry_id AS "InquiryId", t.case_id AS "CaseId",
        {RecordLabelSql("t.person_id", "t.inquiry_id", "t.case_id")} AS "RecordLabel"
        """;

    public async Task<TaskData?> GetAsync(Guid taskId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<TaskRow>(s.Command($"""
            SELECT {ListColumns}, t.notes AS "Notes", t.completed_at AS "CompletedAt",
                   cu.display_name AS "CompletedByName", t.completion_note AS "CompletionNote",
                   cr.display_name AS "CreatedByName", t.xmin::text::bigint AS "Version",
                   t.publicity_id AS "PublicityId", mcm.team_record_label('publicity', t.publicity_id) AS "PublicityLabel",
                   t.referral_id AS "ReferralId", {ReferralLabelSql("t.referral_id")} AS "ReferralLabel"
              FROM mcm.task t
              JOIN mcm.app_user o ON o.id = t.owner_user_id
              LEFT JOIN mcm.app_user cu ON cu.id = t.completed_by
              LEFT JOIN mcm.app_user cr ON cr.id = t.created_by_user
             WHERE t.id = @taskId AND mcm.can_see_task(@userId, t.id)
            """, new { userId = s.UserId, taskId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> InsertAsync(TaskData task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureRecordVisibleAsync(s, task.Record, ct);
        await EnsureOwnerAsync(s, task.OwnerUserId, task.Record, ct);
        // A follow-up task names a referral the user may see, on the task's own case or inquiry (REF-2).
        if (task.ReferralId is { } referralId && !await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.referral r
                                WHERE r.id = @referralId AND mcm.can_see_referral(@userId, r.id)
                                  AND r.case_id IS NOT DISTINCT FROM @CaseId AND r.inquiry_id IS NOT DISTINCT FROM @InquiryId)
                """, new { referralId, userId = s.UserId, task.Record?.CaseId, task.Record?.InquiryId }, ct)))
            throw new RecordNotFoundException("That referral doesn't exist, or you can't see it.");
        var row = await s.Connection.QuerySingleAsync<InsertRow>(s.Command("""
            INSERT INTO mcm.task (title, notes, owner_user_id, due_on, priority, status, person_id, inquiry_id, case_id,
                                  created_by_user, completed_at, completed_by, completion_note, referral_id)
            VALUES (@Title, @Notes, @OwnerUserId, @DueOn::date, @Priority, @Status, @PersonId, @InquiryId, @CaseId,
                    @userId, CASE WHEN @Status <> 'open' THEN now() END, CASE WHEN @Status <> 'open' THEN @userId END,
                    @CompletionNote, @ReferralId)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(task, s.UserId), ct));
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(TaskData task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        await using var s = await sessions.BeginAsync(ct);
        // Only a new owner is checked, so a task of someone who has left can still be finished.
        var current = await s.Connection.QuerySingleOrDefaultAsync<OwnerRow>(s.Command("""
            SELECT owner_user_id AS "OwnerUserId", person_id AS "PersonId", inquiry_id AS "InquiryId", case_id AS "CaseId",
                   status AS "Status"
              FROM mcm.task WHERE id = @Id
            """, new { task.Id }, ct));
        if (current is not null && current.OwnerUserId != task.OwnerUserId)
            await EnsureOwnerAsync(s, task.OwnerUserId, RecordRef.From(current.PersonId, current.InquiryId, current.CaseId), ct);
        // The linked record never changes. Completion is stamped when the status leaves "open"
        // and cleared when it goes back.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.task
               SET title = @Title, notes = @Notes, owner_user_id = @OwnerUserId, due_on = @DueOn::date,
                   priority = @Priority, status = @Status,
                   completed_at = CASE WHEN @Status = 'open' THEN NULL ELSE coalesce(completed_at, now()) END,
                   completed_by = CASE WHEN @Status = 'open' THEN NULL ELSE coalesce(completed_by, @userId) END,
                   completion_note = CASE WHEN @Status = 'open' THEN NULL ELSE @CompletionNote END
             WHERE id = @Id AND xmin::text::bigint = @Version AND mcm.can_edit_task(@userId, id)
            RETURNING xmin::text::bigint
            """, Args(task, s.UserId), ct));
        if (version is null)
        {
            var editable = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_task(@userId, @Id)", new { userId = s.UserId, task.Id }, ct));
            throw editable
                ? new ConcurrencyException("Someone else saved this task after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This task doesn't exist, or you can't change it.");
        }
        // A take-down task done records the publicity's end date (CASE-30): only as it is done,
        // so editing it later never ends publicity running again since.
        if (current?.Status == "open" && task.Status == "done")
            await PublicityDal.EndFromTaskAsync(s, task.Id, ct);
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<IReadOnlyList<TaskListItemData>> ListAsync(TaskListCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var (filter, order) = criteria.Kind switch
        {
            TaskListKind.MyOpen => ("t.owner_user_id = @userId AND t.status = 'open'",
                "t.due_on NULLS LAST, CASE t.priority WHEN 'high' THEN 0 WHEN 'normal' THEN 1 ELSE 2 END, t.created_at"),
            TaskListKind.ForRecord => ("""
                (t.person_id = @recordId AND @kind = 'person' OR t.inquiry_id = @recordId AND @kind = 'inquiry'
                 OR t.case_id = @recordId AND @kind = 'case' OR t.referral_id = @recordId AND @kind = 'referral')
                """, "t.status <> 'open', t.due_on NULLS LAST, t.created_at"),
            TaskListKind.AllOpen => ("""
                t.status = 'open' AND mcm.user_has_role(@userId, 'director')
                AND (@ownerId::uuid IS NULL OR t.owner_user_id = @ownerId)
                """, "t.due_on NULLS LAST, o.display_name, CASE t.priority WHEN 'high' THEN 0 WHEN 'normal' THEN 1 ELSE 2 END, t.created_at"),
            _ => throw new ArgumentOutOfRangeException(nameof(criteria)),
        };
        if (criteria.Kind == TaskListKind.ForRecord && criteria.Record is null)
            throw new ArgumentException("A record is needed.", nameof(criteria));

        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<TaskRow>(s.Command($"""
            SELECT {ListColumns}
              FROM mcm.task t
              JOIN mcm.app_user o ON o.id = t.owner_user_id
             WHERE ({filter}) AND mcm.can_see_task(@userId, t.id)
             ORDER BY {order}
             LIMIT @limit
            """, new { userId = s.UserId, recordId = criteria.Record?.Id, kind = criteria.Record?.Kind, limit = criteria.Limit, ownerId = criteria.OwnerId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new TaskListItemData(r.Id, r.Title, r.OwnerUserId, r.OwnerName, Date(r.DueOn),
            r.Priority, r.Status, RecordRef.From(r.PersonId, r.InquiryId, r.CaseId), r.RecordLabel))];
    }

    public async Task<IReadOnlyList<TaskOwnerData>> ListOwnersAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<OwnerCountRow>(s.Command("""
            SELECT o.id AS "UserId", o.display_name AS "Name", count(*)::int AS "Open",
                   count(*) FILTER (WHERE t.due_on < mcm.local_today())::int AS "Overdue",
                   encode(sha256(convert_to(string_agg(t.id::text, ',' ORDER BY t.id), 'UTF8')), 'hex') AS "Fingerprint"
              FROM mcm.task t
              JOIN mcm.app_user o ON o.id = t.owner_user_id
             WHERE t.status = 'open' AND mcm.user_has_role(@userId, 'director') AND mcm.can_see_task(@userId, t.id)
             GROUP BY o.id, o.display_name
             ORDER BY o.display_name
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new TaskOwnerData(r.UserId, r.Name, r.Open, r.Overdue, r.Fingerprint))];
    }

    public async Task<(int Moved, int Kept)> ReassignOpenAsync(Guid fromUserId, Guid toUserId, string fingerprint, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only a Director can reassign someone else's tasks.");
        if (fromUserId == toUserId)
            throw new ChangeRefusedException("Choose someone else to give the tasks to.");
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@toUserId, 'intake')", new { toUserId }, ct)))
            throw new ChangeRefusedException("A task can only be given to someone on the intake team, a case worker or a Director.");
        // The tasks the Director looked at, locked, and only those: a task added, closed or
        // given away since then refuses the whole move.
        var ids = (await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT t.id FROM mcm.task t
             WHERE t.owner_user_id = @fromUserId AND t.status = 'open' AND mcm.can_see_task(@userId, t.id)
             ORDER BY t.id
               FOR UPDATE
            """, new { userId = s.UserId, fromUserId }, ct))).ToArray();
        var current = ids.Length == 0 ? string.Empty : Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join(',', ids.Select(i => i.ToString("D"))))));
        if (!string.Equals(current, fingerprint, StringComparison.Ordinal))
            throw new ConcurrencyException("Their open tasks changed since you opened the list. Look at the list again, then reassign.");
        // Each one moves if its new owner can see its record too; the rest stay, so nobody is
        // given a task they couldn't open.
        var moved = await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.task t
               SET owner_user_id = @toUserId
             WHERE t.id = ANY(@ids)
               AND (t.person_id IS NULL AND t.inquiry_id IS NULL AND t.case_id IS NULL
                    OR mcm.can_see_link(@toUserId, t.person_id, t.inquiry_id, t.case_id))
            """, new { ids, toUserId }, ct));
        await s.CommitAsync(ct);
        return (moved, ids.Length - moved);
    }

    private sealed class OwnerCountRow
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Open { get; set; }
        public int Overdue { get; set; }
        public string Fingerprint { get; set; } = string.Empty;
    }

    public async Task<string?> GetRecordLabelAsync(RecordRef record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var s = await sessions.BeginAsync(ct);
        var label = await s.Connection.ExecuteScalarAsync<string?>(s.Command($"""
            SELECT {RecordLabelSql("@PersonId", "@InquiryId", "@CaseId")}
             WHERE mcm.can_see_link(@userId, @PersonId, @InquiryId, @CaseId)
            """, new { userId = s.UserId, record.PersonId, record.InquiryId, record.CaseId }, ct));
        await s.CommitAsync(ct);
        return label;
    }

    internal static async Task EnsureRecordVisibleAsync(DbSession s, RecordRef? record, CancellationToken ct)
    {
        if (record is null)
            return;
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_link(@userId, @PersonId, @InquiryId, @CaseId)",
                new { userId = s.UserId, record.PersonId, record.InquiryId, record.CaseId }, ct)))
            throw new RecordNotFoundException("That record doesn't exist, or you can't see it.");
    }

    /// <summary>
    /// A task can be given only to an active user who works with records and, for a task on a
    /// record, who can see that record (otherwise the task would vanish from their list).
    /// </summary>
    private static async Task EnsureOwnerAsync(DbSession s, Guid ownerId, RecordRef? record, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@ownerId, 'intake')", new { ownerId }, ct)))
            throw new ChangeRefusedException("A task can only be given to someone on the intake team, a case worker or a Director.");
        if (record is not null && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_link(@ownerId, @PersonId, @InquiryId, @CaseId)",
                new { ownerId, record.PersonId, record.InquiryId, record.CaseId }, ct)))
            throw new ChangeRefusedException("That person can't see this record, so the task can't be given to them.");
    }

    private sealed class OwnerRow
    {
        public Guid OwnerUserId { get; set; }
        public Guid? PersonId { get; set; }
        public Guid? InquiryId { get; set; }
        public Guid? CaseId { get; set; }
        public string? Status { get; set; }
    }

    internal static DateOnly? Date(DateTime? value) => value is { } d ? DateOnly.FromDateTime(d) : null;

    private static DynamicParameters Args(TaskData t, Guid? userId)
    {
        var args = new DynamicParameters(new
        {
            t.Id,
            t.Title,
            t.Notes,
            t.OwnerUserId,
            DueOn = t.DueOn?.ToDateTime(TimeOnly.MinValue),
            t.Priority,
            t.Status,
            t.Record?.PersonId,
            t.Record?.InquiryId,
            t.Record?.CaseId,
            t.CompletionNote,
            t.Version,
            t.ReferralId,
        });
        args.Add("userId", userId);
        return args;
    }

    private sealed class InsertRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }

    private sealed class TaskRow
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Notes { get; set; }
        public Guid OwnerUserId { get; set; }
        public string? OwnerName { get; set; }
        public DateTime? DueOn { get; set; }
        public string Priority { get; set; } = "normal";
        public string Status { get; set; } = "open";
        public Guid? PersonId { get; set; }
        public Guid? InquiryId { get; set; }
        public Guid? CaseId { get; set; }
        public string? RecordLabel { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? CompletedByName { get; set; }
        public string? CompletionNote { get; set; }
        public string? CreatedByName { get; set; }
        public long Version { get; set; }
        public Guid? PublicityId { get; set; }
        public string? PublicityLabel { get; set; }
        public Guid? ReferralId { get; set; }
        public string? ReferralLabel { get; set; }

        public TaskData ToData() => new(Id, Title, Notes, OwnerUserId, OwnerName, Date(DueOn), Priority, Status,
            RecordRef.From(PersonId, InquiryId, CaseId), RecordLabel,
            CompletedAt is { } at ? InquiryDal.Utc(at) : null, CompletedByName, CompletionNote, CreatedByName, Version,
            PublicityId, PublicityLabel, ReferralId, ReferralLabel);
    }
}
