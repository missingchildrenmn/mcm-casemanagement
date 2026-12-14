using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Activities are read and changed only through <c>mcm.can_see_activity</c> and
/// <c>mcm.can_edit_activity</c> (or the parent inquiry's or case's check on insert). The
/// application login can't delete them (ACT-3).
/// </summary>
public sealed class ActivityDal(DbSessionFactory sessions) : IActivityDal
{
    private const string ListColumns = """
        a.id AS "Id", a.inquiry_id AS "InquiryId", coalesce(i.number, c.number) AS "ParentNumber",
        t.name AS "TypeName", a.occurred_at AS "OccurredAt", a.duration_minutes AS "DurationMinutes",
        a.narrative AS "Narrative", a.next_steps AS "NextSteps", u.display_name AS "RecordedByName"
        """;

    private const string ListFrom = """
          FROM mcm.activity a
          JOIN mcm.activity_type t ON t.id = a.type_id
          LEFT JOIN mcm.inquiry i ON i.id = a.inquiry_id
          LEFT JOIN mcm.case_file c ON c.id = a.case_id
          LEFT JOIN mcm.app_user u ON u.id = a.recorded_by
        """;

    public async Task<ActivityData?> GetAsync(Guid activityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ActivityRow>(s.Command("""
            SELECT a.id AS "Id", a.inquiry_id AS "InquiryId", a.case_id AS "CaseId",
                   coalesce(i.number, c.number) AS "ParentNumber", a.type_id AS "TypeId",
                   a.occurred_at AS "OccurredAt", a.duration_minutes AS "DurationMinutes",
                   a.participants AS "Participants", a.narrative AS "Narrative", a.next_steps AS "NextSteps",
                   a.information_source AS "InformationSource", u.display_name AS "RecordedByName",
                   a.xmin::text::bigint AS "Version", ty.name AS "TypeName"
              FROM mcm.activity a
              JOIN mcm.activity_type ty ON ty.id = a.type_id
              LEFT JOIN mcm.inquiry i ON i.id = a.inquiry_id
              LEFT JOIN mcm.case_file c ON c.id = a.case_id
              LEFT JOIN mcm.app_user u ON u.id = a.recorded_by
             WHERE a.id = @activityId AND mcm.can_see_activity(@userId, a.id)
            """, new { userId = s.UserId, activityId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new ActivityData(row.Id, row.InquiryId, row.CaseId, row.ParentNumber, row.TypeId,
            InquiryDal.Utc(row.OccurredAt), row.DurationMinutes, row.Participants, row.Narrative, row.NextSteps,
            row.InformationSource, row.RecordedByName, row.Version, row.TypeName);
    }

    public async Task<(Guid Id, long Version)> InsertAsync(ActivityData activity, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT CASE WHEN @InquiryId::uuid IS NOT NULL THEN mcm.can_edit_inquiry(@userId, @InquiryId)
                            ELSE mcm.can_edit_case(@userId, @CaseId) END
                """, new { activity.InquiryId, activity.CaseId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't add activities to this record.");
        await EnsureConsentAsync(s, activity.CaseId, activity.TypeId, ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<InsertRow>(s.Command("""
            INSERT INTO mcm.activity (inquiry_id, case_id, type_id, occurred_at, duration_minutes, participants,
                                      narrative, next_steps, information_source, recorded_by)
            SELECT @InquiryId, @CaseId, @TypeId, @OccurredAt, @DurationMinutes, @Participants,
                   @Narrative, @NextSteps, @InformationSource, @userId
             WHERE CASE WHEN @InquiryId::uuid IS NOT NULL THEN mcm.can_edit_inquiry(@userId, @InquiryId)
                        ELSE mcm.can_edit_case(@userId, @CaseId) END
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(activity, s.UserId), ct))
            ?? throw new RecordNotFoundException("You can't add activities to this record.");
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(ActivityData activity, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        await using var s = await sessions.BeginAsync(ct);
        // Changing an activity to a type that needs consent is checked like a new one; an
        // activity recorded under a form withdrawn since stays as it was (CASE-28).
        var stored = await s.Connection.QuerySingleOrDefaultAsync<StoredRow>(s.Command(
            "SELECT case_id AS \"CaseId\", type_id AS \"TypeId\" FROM mcm.activity WHERE id = @Id AND mcm.can_edit_activity(@userId, id)",
            new { activity.Id, userId = s.UserId }, ct));
        if (stored is not null && stored.TypeId != activity.TypeId)
            await EnsureConsentAsync(s, stored.CaseId, activity.TypeId, ct);
        // The inquiry or case an activity belongs to never changes.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.activity
               SET type_id = @TypeId, occurred_at = @OccurredAt, duration_minutes = @DurationMinutes,
                   participants = @Participants, narrative = @Narrative, next_steps = @NextSteps,
                   information_source = @InformationSource
             WHERE id = @Id AND xmin::text::bigint = @Version AND mcm.can_edit_activity(@userId, id)
            RETURNING xmin::text::bigint
            """, Args(activity, s.UserId), ct));
        if (version is null)
        {
            var editable = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_activity(@userId, @Id)", new { userId = s.UserId, activity.Id }, ct));
            throw editable
                ? new ConcurrencyException("Someone else saved this activity after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This activity doesn't exist, or you can't change it.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<IReadOnlyList<ActivityListItemData>> ListForInquiryAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ListRow>(s.Command($"""
            SELECT {ListColumns}
            {ListFrom}
             WHERE a.inquiry_id = @inquiryId AND mcm.can_see_inquiry(@userId, @inquiryId)
             ORDER BY a.occurred_at DESC, a.id DESC
            """, new { userId = s.UserId, inquiryId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<ActivityListItemData>> ListRecentForPersonAsync(Guid personId, int limit, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ListRow>(s.Command($"""
            SELECT {ListColumns}
            {ListFrom}
             WHERE a.inquiry_id IN (
                       SELECT x.id FROM mcm.inquiry x
                         LEFT JOIN mcm.inquiry_help_request h ON h.inquiry_id = x.id
                        WHERE x.caller_person_id = @personId OR h.subject_person_id = @personId)
               AND mcm.can_see_inquiry(@userId, a.inquiry_id)
             ORDER BY a.occurred_at DESC, a.id DESC
             LIMIT @limit
            """, new { userId = s.UserId, personId, limit }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<LookupData>> ListTypesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT id AS "Id", name AS "Name", NULL::text AS "Code" FROM mcm.activity_type
             -- For inquiries: a type that needs signed consent is recorded only on a case (CASE-28).
             WHERE NOT retired AND consent_service_id IS NULL ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static DynamicParameters Args(ActivityData a, Guid? userId)
    {
        var args = new DynamicParameters(new
        {
            a.Id,
            a.InquiryId,
            a.CaseId,
            a.TypeId,
            OccurredAt = a.OccurredAt.UtcDateTime,
            a.DurationMinutes,
            a.Participants,
            a.Narrative,
            a.NextSteps,
            a.InformationSource,
            a.Version,
        });
        args.Add("userId", userId);
        return args;
    }

    private sealed class ActivityRow
    {
        public Guid Id { get; set; }
        public Guid? InquiryId { get; set; }
        public Guid? CaseId { get; set; }
        public string? ParentNumber { get; set; }
        public Guid TypeId { get; set; }
        public DateTime OccurredAt { get; set; }
        public int? DurationMinutes { get; set; }
        public string? Participants { get; set; }
        public string? Narrative { get; set; }
        public string? NextSteps { get; set; }
        public string? InformationSource { get; set; }
        public string? RecordedByName { get; set; }
        public string? TypeName { get; set; }
        public long Version { get; set; }
    }

    /// <summary>
    /// An activity whose type belongs to a service needing consent (search assistance) is
    /// recorded only on a case with a current signed consent form covering it (CASE-28). A
    /// service the Administrator has retired no longer needs consent.
    /// </summary>
    private static async Task EnsureConsentAsync(DbSession s, Guid? caseId, Guid typeId, CancellationToken ct)
    {
        var service = await s.Connection.QuerySingleOrDefaultAsync<ServiceRow>(s.Command("""
            SELECT cs.id AS "Id", cs.name AS "Name"
              FROM mcm.activity_type t
              JOIN mcm.consent_service cs ON cs.id = t.consent_service_id AND NOT cs.retired
             WHERE t.id = @typeId
            """, new { typeId }, ct));
        if (service is null)
            return;
        // The covering forms are held until this transaction ends, so a withdrawal waits for it
        // (and one that commits first is seen: withdrawn_at is checked on the locked row).
        var covered = caseId is not null && (await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT k.id FROM mcm.consent k
              JOIN mcm.consent_covered_service x ON x.consent_id = k.id AND x.service_id = @serviceId
             WHERE k.case_id = @caseId AND k.withdrawn_at IS NULL AND mcm.consent_is_current(k.id)
               FOR SHARE OF k
            """, new { caseId, serviceId = service.Id }, ct))).Any();
        if (covered)
            return;
        throw new ChangeRefusedException(caseId is null
            ? $"{service.Name} needs a case with a signed consent form, so it isn't recorded on an inquiry (CASE-28)."
            : $"No signed consent form covering {service.Name.ToLowerInvariant()} is on file for this case, so it can't be recorded (CASE-28).");
    }

    private sealed class ServiceRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class StoredRow
    {
        public Guid? CaseId { get; set; }
        public Guid TypeId { get; set; }
    }


    private sealed class InsertRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }

    private sealed class ListRow
    {
        public Guid Id { get; set; }
        public Guid? InquiryId { get; set; }
        public string? ParentNumber { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public DateTime OccurredAt { get; set; }
        public int? DurationMinutes { get; set; }
        public string? Narrative { get; set; }
        public string? NextSteps { get; set; }
        public string? RecordedByName { get; set; }

        public ActivityListItemData ToData() => new(Id, InquiryId, ParentNumber, TypeName, InquiryDal.Utc(OccurredAt),
            DurationMinutes, Narrative, NextSteps, RecordedByName);
    }
}
