using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Every query filters with <c>mcm.can_see_inquiry</c> or <c>mcm.can_edit_inquiry</c> for the
/// session's user (INQ-7, TIP-12).
/// </summary>
public sealed class InquiryDal(DbSessionFactory sessions) : IInquiryDal
{
    private const string NotEditable = "This inquiry doesn't exist, or you can't change it.";

    public async Task<InquiryData?> GetAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, inquiryId };
        var row = await s.Connection.QuerySingleOrDefaultAsync<InquiryRow>(s.Command("""
            SELECT i.id AS "Id", i.number AS "Number", i.received_at AS "ReceivedAt", i.channel AS "Channel",
                   i.type_id AS "TypeId", t.code AS "TypeCode", t.name AS "TypeName", ft.name AS "FirstTypeName",
                   i.recorded_at AS "RecordedAt", ru.display_name AS "RecordedByName",
                   -- TIP-2: a protected source is returned only to those who may see it.
                   NOT src.visible AS "SourceHidden",
                   CASE WHEN src.visible THEN i.caller_name END AS "CallerName",
                   CASE WHEN src.visible THEN i.caller_phone END AS "CallerPhone",
                   CASE WHEN src.visible THEN i.caller_person_id END AS "CallerPersonId",
                   CASE WHEN src.visible THEN nullif(btrim(cp.given_name || ' ' || cp.family_name), '') END AS "CallerPersonName",
                   i.about_name AS "AboutName", i.about_age AS "AboutAge",
                   i.police_agency AS "PoliceAgency", i.police_case_number AS "PoliceCaseNumber",
                   i.description AS "Description", i.description_source AS "DescriptionSource",
                   i.status AS "Status", i.related_inquiry_id AS "RelatedInquiryId",
                   i.xmin::text::bigint AS "Version"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
              JOIN mcm.inquiry_type ft ON ft.id = i.first_type_id
              LEFT JOIN mcm.app_user ru ON ru.id = i.recorded_by
              CROSS JOIN LATERAL (SELECT mcm.can_see_tip_source(@userId, i.id) AS visible) src
              LEFT JOIN mcm.person cp ON cp.id = i.caller_person_id
             WHERE i.id = @inquiryId AND mcm.can_see_inquiry(@userId, i.id)
            """, args, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }

        var help = await s.Connection.QuerySingleOrDefaultAsync<HelpRow>(s.Command("""
            SELECT h.subject_person_id AS "SubjectPersonId",
                   nullif(btrim(p.given_name || ' ' || p.family_name), '') AS "SubjectPersonName",
                   h.last_contact AS "LastContact", h.last_contact_source AS "LastContactSource",
                   h.evidence_status AS "EvidenceStatus", h.priority AS "Priority",
                   h.assigned_user_id AS "AssignedUserId", h.disposition AS "Disposition"
              FROM mcm.inquiry_help_request h
              LEFT JOIN mcm.person p ON p.id = h.subject_person_id
             WHERE h.inquiry_id = @inquiryId
            """, args, ct));
        var tip = await s.Connection.QuerySingleOrDefaultAsync<TipRow>(s.Command("""
            SELECT information_at AS "InformationAt", information_approximate AS "InformationApproximate",
                   information_when_text AS "InformationWhenText", information_where AS "InformationWhere",
                   source_protected AS "SourceProtected", verification AS "Verification",
                   follow_up_user_id AS "FollowUpUserId"
              FROM mcm.inquiry_tip WHERE inquiry_id = @inquiryId
            """, args, ct));
        var linked = await s.Connection.QueryAsync<LinkedInquiryData>(s.Command("""
            SELECT o.id AS "Id", o.number AS "Number", t.name AS "TypeName"
              FROM mcm.inquiry i
              JOIN mcm.inquiry o ON o.id = i.related_inquiry_id OR o.related_inquiry_id = i.id
              JOIN mcm.inquiry_type t ON t.id = o.type_id
             WHERE i.id = @inquiryId AND o.id <> i.id AND mcm.can_see_inquiry(@userId, o.id)
             ORDER BY o.received_at
            """, args, ct));
        await s.CommitAsync(ct);

        return new InquiryData(row.Id, row.Number, Utc(row.ReceivedAt), row.Channel, row.TypeId, row.TypeCode,
            row.TypeName, row.FirstTypeName, Utc(row.RecordedAt), row.RecordedByName, row.CallerName, row.CallerPhone,
            row.CallerPersonId, row.CallerPersonName, row.AboutName, row.AboutAge, row.PoliceAgency,
            row.PoliceCaseNumber, row.Description, row.DescriptionSource, row.Status, row.RelatedInquiryId, row.Version,
            help is null ? null : new HelpRequestData(help.SubjectPersonId, help.SubjectPersonName, help.LastContact,
                help.LastContactSource, help.EvidenceStatus, help.Priority, help.AssignedUserId, help.Disposition),
            tip is null ? null : new TipData(tip.InformationAt is { } at ? Utc(at) : null, tip.InformationApproximate,
                tip.InformationWhenText, tip.InformationWhere, tip.SourceProtected, tip.Verification, tip.FollowUpUserId),
            [.. linked], row.SourceHidden);
    }

    public async Task<InquiryInsertResult> InsertAsync(InquiryData inquiry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't record inquiries.");
        if (inquiry.RelatedInquiryId is { } related && !await CanSeeAsync(s, related, ct))
            throw new RecordNotFoundException("The linked inquiry doesn't exist, or you can't see it.");

        // Numbers are given out one at a time, so two inquiries saved at once can't get the same one.
        await s.Connection.ExecuteAsync(s.Command("SELECT pg_advisory_xact_lock(hashtext('mcm.inquiry.number'))", null, ct));
        var prefix = "I-" + McmTime.ToLocal(inquiry.ReceivedAt).ToString("yy-MMdd", System.Globalization.CultureInfo.InvariantCulture);
        // The day's highest sequence, not a count, so a missing number is never given out twice.
        var last = await s.Connection.ExecuteScalarAsync<int>(s.Command(
            "SELECT coalesce(max(split_part(number, '-', 4)::int), 0) FROM mcm.inquiry WHERE number LIKE @pattern",
            new { pattern = prefix + "-%" }, ct));
        var number = $"{prefix}-{last + 1:00}";

        var args = InquiryArgs(inquiry, s.UserId);
        args.Add("number", number);
        var result = await s.Connection.QuerySingleAsync<InsertRow>(s.Command("""
            INSERT INTO mcm.inquiry (number, received_at, channel, type_id, first_type_id, recorded_by,
                                     caller_name, caller_phone, caller_person_id, about_name, about_age,
                                     police_agency, police_case_number, description, description_source,
                                     status, closed_at, related_inquiry_id)
            VALUES (@number, @ReceivedAt, @Channel, @TypeId, @TypeId, @userId,
                    @CallerName, @CallerPhone, @CallerPersonId, @AboutName, @AboutAge,
                    @PoliceAgency, @PoliceCaseNumber, @Description, @DescriptionSource,
                    @Status, CASE WHEN @Status = 'closed' THEN now() END, @RelatedInquiryId)
            RETURNING id AS "Id", recorded_at AS "RecordedAt", xmin::text::bigint AS "Version"
            """, args, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.inquiry_status_history (inquiry_id, from_status, to_status, changed_by)
            VALUES (@id, NULL, @status, @userId)
            """, new { id = result.Id, status = inquiry.Status, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new InquiryInsertResult(result.Id, number, Utc(result.RecordedAt), result.Version);
    }

    public async Task<long> UpdateAsync(InquiryData inquiry, string? statusChangeReason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        await using var s = await sessions.BeginAsync(ct);
        var before = await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
            "SELECT status FROM mcm.inquiry WHERE id = @Id AND mcm.can_edit_inquiry(@userId, id)",
            new { inquiry.Id, userId = s.UserId }, ct))
            ?? throw new RecordNotFoundException(NotEditable);
        if (inquiry.RelatedInquiryId is { } related && !await CanSeeAsync(s, related, ct))
            throw new RecordNotFoundException("The linked inquiry doesn't exist, or you can't see it.");
        // TIP-12: a tip attached to a case stays a tip (the database refuses it too).
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.inquiry i JOIN mcm.tip_case tc ON tc.inquiry_id = i.id
                            WHERE i.id = @Id AND i.type_id IS DISTINCT FROM @TypeId)
            """, new { inquiry.Id, inquiry.TypeId }, ct)))
            throw new ChangeRefusedException("This tip is attached to a case, so it stays a tip. Detach it from its cases first.");

        var args = InquiryArgs(inquiry, s.UserId);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.inquiry
               SET received_at = @ReceivedAt, channel = @Channel, type_id = @TypeId,
                   -- TIP-2: a caller the user may not see is kept as it is (they were given nulls).
                   caller_name = CASE WHEN src.visible THEN @CallerName ELSE caller_name END,
                   caller_phone = CASE WHEN src.visible THEN @CallerPhone ELSE caller_phone END,
                   caller_person_id = CASE WHEN src.visible THEN @CallerPersonId ELSE caller_person_id END,
                   about_name = @AboutName, about_age = @AboutAge, police_agency = @PoliceAgency,
                   police_case_number = @PoliceCaseNumber, description = @Description,
                   description_source = @DescriptionSource, status = @Status,
                   closed_at = CASE WHEN @Status = 'closed' THEN coalesce(closed_at, now()) END,
                   related_inquiry_id = @RelatedInquiryId
              FROM (SELECT mcm.can_see_tip_source(@userId, @Id) AS visible) src
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, args, ct))
            ?? throw new ConcurrencyException("Someone else saved this inquiry after you opened it. Reload to see their changes, then make yours again.");
        // A change can take the inquiry out of the user's reach (a tip past the intake window,
        // TIP-12; a protected person or the user's own record, TEAM-8, TEAM-11); refuse it instead
        // of saving something they then can't open.
        await EnsureStillEditableAsync(s, inquiry.Id, ct);
        if (before != inquiry.Status)
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.inquiry_status_history (inquiry_id, from_status, to_status, reason, changed_by)
                VALUES (@Id, @before, @Status, @reason, @userId)
                """, new { inquiry.Id, before, inquiry.Status, reason = statusChangeReason, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return version;
    }

    private static async Task EnsureStillEditableAsync(DbSession s, Guid inquiryId, CancellationToken ct)
    {
        var (editable, hidden) = await s.Connection.QuerySingleAsync<(bool, bool)>(s.Command(
            "SELECT mcm.can_edit_inquiry(@userId, @inquiryId), mcm.inquiry_hidden_from(@userId, @inquiryId)",
            new { userId = s.UserId, inquiryId }, ct));
        if (editable)
            return;
        throw new ChangeRefusedException(hidden
            ? "This would link the inquiry to a member of the MCM team, or to you: such inquiries are handled by Directors (or the person who recorded it). Ask a Director."
            : "This can't be made a tip by you now: tips older than the intake window are seen only by case workers and Directors. Ask one of them to change the type.");
    }

    public async Task UpsertHelpRequestAsync(Guid inquiryId, HelpRequestData data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await using var s = await sessions.BeginAsync(ct);
        var count = await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.inquiry_help_request (inquiry_id, subject_person_id, last_contact, last_contact_source,
                                                  evidence_status, priority, assigned_user_id, disposition)
            SELECT @inquiryId, @SubjectPersonId, @LastContact, @LastContactSource, @EvidenceStatus, @Priority,
                   @AssignedUserId, @Disposition
             WHERE mcm.can_edit_inquiry(@userId, @inquiryId)
            ON CONFLICT (inquiry_id) DO UPDATE
               SET subject_person_id = excluded.subject_person_id, last_contact = excluded.last_contact,
                   last_contact_source = excluded.last_contact_source, evidence_status = excluded.evidence_status,
                   priority = excluded.priority, assigned_user_id = excluded.assigned_user_id,
                   disposition = excluded.disposition
            """, new
            {
                inquiryId, userId = s.UserId, data.SubjectPersonId, data.LastContact, data.LastContactSource,
                data.EvidenceStatus, data.Priority, data.AssignedUserId, data.Disposition,
            }, ct));
        if (count != 1)
            throw new RecordNotFoundException(NotEditable);
        await EnsureStillEditableAsync(s, inquiryId, ct);
        await s.CommitAsync(ct);
    }

    public async Task UpsertTipAsync(Guid inquiryId, TipData data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await using var s = await sessions.BeginAsync(ct);
        var count = await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.inquiry_tip (inquiry_id, information_at, information_approximate, information_when_text,
                                         information_where, source_protected, verification, follow_up_user_id)
            SELECT @inquiryId, @InformationAt, @InformationApproximate, @InformationWhenText, @InformationWhere,
                   @SourceProtected, @Verification, @FollowUpUserId
             WHERE mcm.can_edit_inquiry(@userId, @inquiryId)
            ON CONFLICT (inquiry_id) DO UPDATE
               SET information_at = excluded.information_at,
                   information_approximate = excluded.information_approximate,
                   information_when_text = excluded.information_when_text,
                   information_where = excluded.information_where,
                   -- Only one who may see the source may unprotect it (TIP-2).
                   source_protected = CASE WHEN mcm.can_see_tip_source(@userId, @inquiryId) THEN excluded.source_protected
                                           ELSE mcm.inquiry_tip.source_protected END,
                   verification = excluded.verification, follow_up_user_id = excluded.follow_up_user_id
            """, new
            {
                inquiryId, userId = s.UserId, InformationAt = data.InformationAt?.UtcDateTime,
                data.InformationApproximate, data.InformationWhenText, data.InformationWhere, data.SourceProtected,
                data.Verification, data.FollowUpUserId,
            }, ct));
        if (count != 1)
            throw new RecordNotFoundException(NotEditable);
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<InquiryListItemData>> ListAsync(InquiryListCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var (filter, order) = criteria.Kind switch
        {
            InquiryListKind.Recent => ("TRUE", "i.received_at DESC"),
            InquiryListKind.Unclassified => ("t.code = 'unclassified' AND i.status = 'open'", "i.received_at"),
            InquiryListKind.OpenHelpRequests => ("t.code = 'help_request' AND i.status = 'open'", "i.received_at"),
            InquiryListKind.NewTips => ("t.code = 'tip' AND now() < i.recorded_at + make_interval(hours => mcm.tip_window_hours())", "i.recorded_at"),
            InquiryListKind.MyOpen => ("""
                i.status = 'open' AND (i.recorded_by = @userId OR h.assigned_user_id = @userId OR tp.follow_up_user_id = @userId)
                """, "i.received_at DESC"),
            // TIP-2: a protected tip never shows in its caller's history for those who can't see the source.
            InquiryListKind.ForPerson => ("((i.caller_person_id = @personId AND mcm.can_see_tip_source(@userId, i.id)) OR h.subject_person_id = @personId)", "i.received_at DESC"),
            _ => throw new ArgumentOutOfRangeException(nameof(criteria)),
        };

        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ListRow>(s.Command($"""
            SELECT i.id AS "Id", i.number AS "Number", i.received_at AS "ReceivedAt", t.name AS "TypeName",
                   t.code AS "TypeCode", i.status AS "Status",
                   CASE WHEN src.visible THEN i.caller_name END AS "CallerName", NOT src.visible AS "SourceHidden",
                   i.about_name AS "AboutName", h.priority AS "Priority", h.disposition AS "Disposition",
                   coalesce(tp.source_protected, false) AS "SourceProtected",
                   CASE WHEN @personId::uuid IS NULL THEN NULL
                        WHEN i.caller_person_id = @personId AND src.visible AND h.subject_person_id = @personId THEN 'caller and subject'
                        WHEN i.caller_person_id = @personId AND src.visible THEN 'caller'
                        ELSE 'subject' END AS "PersonRole"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
              LEFT JOIN mcm.inquiry_help_request h ON h.inquiry_id = i.id
              LEFT JOIN mcm.inquiry_tip tp ON tp.inquiry_id = i.id
              CROSS JOIN LATERAL (SELECT mcm.can_see_tip_source(@userId, i.id) AS visible) src
             WHERE ({filter}) AND mcm.can_see_inquiry(@userId, i.id)
             ORDER BY {order}
             LIMIT @limit
            """, new { userId = s.UserId, personId = criteria.PersonId, limit = criteria.Limit }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new InquiryListItemData(r.Id, r.Number, Utc(r.ReceivedAt), r.TypeName, r.TypeCode,
            r.Status, r.CallerName, r.AboutName, r.Priority, r.Disposition, r.SourceProtected, r.PersonRole, r.SourceHidden))];
    }

    public async Task<IReadOnlyList<StatusChangeData>> ListStatusHistoryAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<StatusRow>(s.Command("""
            SELECT h.from_status AS "FromStatus", h.to_status AS "ToStatus", h.reason AS "Reason",
                   h.changed_at AS "ChangedAt", u.display_name AS "ChangedByName"
              FROM mcm.inquiry_status_history h
              LEFT JOIN mcm.app_user u ON u.id = h.changed_by
             WHERE h.inquiry_id = @inquiryId AND mcm.can_see_inquiry(@userId, @inquiryId)
             ORDER BY h.changed_at, h.id
            """, new { userId = s.UserId, inquiryId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new StatusChangeData(r.FromStatus, r.ToStatus, r.Reason, Utc(r.ChangedAt), r.ChangedByName))];
    }

    public async Task<IReadOnlyList<LookupData>> ListTypesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT id AS "Id", name AS "Name", code AS "Code" FROM mcm.inquiry_type
             WHERE NOT retired ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListRecordUsersAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT u.id AS "Id", u.display_name AS "Name", NULL::text AS "Code"
              FROM mcm.app_user u
             WHERE u.status = 'active' AND mcm.user_has_role(u.id, 'intake')
               AND mcm.user_has_role(@userId, 'intake')
             ORDER BY u.display_name
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static async Task<bool> CanSeeAsync(DbSession s, Guid inquiryId, CancellationToken ct)
        => await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT mcm.can_see_inquiry(@userId, @inquiryId)", new { userId = s.UserId, inquiryId }, ct));

    private static DynamicParameters InquiryArgs(InquiryData i, Guid? userId)
    {
        var args = new DynamicParameters(new
        {
            i.Id,
            ReceivedAt = i.ReceivedAt.UtcDateTime,
            i.Channel,
            i.TypeId,
            i.CallerName,
            i.CallerPhone,
            i.CallerPersonId,
            i.AboutName,
            i.AboutAge,
            i.PoliceAgency,
            i.PoliceCaseNumber,
            i.Description,
            i.DescriptionSource,
            i.Status,
            i.RelatedInquiryId,
            i.Version,
        });
        args.Add("userId", userId);
        return args;
    }

    internal static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private sealed class InquiryRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public DateTime ReceivedAt { get; set; }
        public string? Channel { get; set; }
        public Guid TypeId { get; set; }
        public string? TypeCode { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string FirstTypeName { get; set; } = string.Empty;
        public DateTime RecordedAt { get; set; }
        public string? RecordedByName { get; set; }
        public string? CallerName { get; set; }
        public string? CallerPhone { get; set; }
        public Guid? CallerPersonId { get; set; }
        public string? CallerPersonName { get; set; }
        public string? AboutName { get; set; }
        public string? AboutAge { get; set; }
        public string? PoliceAgency { get; set; }
        public string? PoliceCaseNumber { get; set; }
        public string? Description { get; set; }
        public string? DescriptionSource { get; set; }
        public string Status { get; set; } = string.Empty;
        public Guid? RelatedInquiryId { get; set; }
        public long Version { get; set; }
        public bool SourceHidden { get; set; }
    }

    private sealed class HelpRow
    {
        public Guid? SubjectPersonId { get; set; }
        public string? SubjectPersonName { get; set; }
        public string? LastContact { get; set; }
        public string? LastContactSource { get; set; }
        public string? EvidenceStatus { get; set; }
        public string? Priority { get; set; }
        public Guid? AssignedUserId { get; set; }
        public string? Disposition { get; set; }
    }

    private sealed class TipRow
    {
        public DateTime? InformationAt { get; set; }
        public bool InformationApproximate { get; set; }
        public string? InformationWhenText { get; set; }
        public string? InformationWhere { get; set; }
        public bool SourceProtected { get; set; }
        public string Verification { get; set; } = "unverified";
        public Guid? FollowUpUserId { get; set; }
    }

    private sealed class InsertRow
    {
        public Guid Id { get; set; }
        public DateTime RecordedAt { get; set; }
        public long Version { get; set; }
    }

    private sealed class ListRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public DateTime ReceivedAt { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string? TypeCode { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? CallerName { get; set; }
        public string? AboutName { get; set; }
        public string? Priority { get; set; }
        public string? Disposition { get; set; }
        public bool SourceProtected { get; set; }
        public string? PersonRole { get; set; }
        public bool SourceHidden { get; set; }
    }

    private sealed class StatusRow
    {
        public string? FromStatus { get; set; }
        public string ToStatus { get; set; } = string.Empty;
        public string? Reason { get; set; }
        public DateTime ChangedAt { get; set; }
        public string? ChangedByName { get; set; }
    }
}
