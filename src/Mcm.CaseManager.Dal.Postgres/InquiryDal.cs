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
                   i.xmin::text::bigint AS "Version", i.back_entered AS "BackEntered"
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
        var form = await GetIntakeFormAsync(s, inquiryId, ct);
        await s.CommitAsync(ct);

        return new InquiryData(row.Id, row.Number, Utc(row.ReceivedAt), row.Channel, row.TypeId, row.TypeCode,
            row.TypeName, row.FirstTypeName, Utc(row.RecordedAt), row.RecordedByName, row.CallerName, row.CallerPhone,
            row.CallerPersonId, row.CallerPersonName, row.AboutName, row.AboutAge, row.PoliceAgency,
            row.PoliceCaseNumber, row.Description, row.DescriptionSource, row.Status, row.RelatedInquiryId, row.Version,
            help is null ? null : new HelpRequestData(help.SubjectPersonId, help.SubjectPersonName, help.LastContact,
                help.LastContactSource, help.EvidenceStatus, help.Priority, help.AssignedUserId, help.Disposition),
            tip is null ? null : new TipData(tip.InformationAt is { } at ? Utc(at) : null, tip.InformationApproximate,
                tip.InformationWhenText, tip.InformationWhere, tip.SourceProtected, tip.Verification, tip.FollowUpUserId),
            [.. linked], row.SourceHidden, row.BackEntered, form);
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
                                     status, closed_at, related_inquiry_id, back_entered)
            VALUES (@number, @ReceivedAt, @Channel, @TypeId, @TypeId, @userId,
                    @CallerName, @CallerPhone, @CallerPersonId, @AboutName, @AboutAge,
                    @PoliceAgency, @PoliceCaseNumber, @Description, @DescriptionSource,
                    -- HIST-1: a paper record closed when it was received, as far as the app knows.
                    @Status, CASE WHEN @Status = 'closed' THEN CASE WHEN @BackEntered THEN @ReceivedAt ELSE now() END END,
                    @RelatedInquiryId, @BackEntered)
            RETURNING id AS "Id", recorded_at AS "RecordedAt", xmin::text::bigint AS "Version"
            """, args, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.inquiry_status_history (inquiry_id, from_status, to_status, changed_at, changed_by)
            VALUES (@id, NULL, @status, CASE WHEN @backEntered THEN @receivedAt ELSE now() END, @userId)
            """, new { id = result.Id, status = inquiry.Status, backEntered = inquiry.BackEntered, receivedAt = inquiry.ReceivedAt.UtcDateTime, userId = s.UserId }, ct));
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
                   -- HIST-1: a back-entered inquiry saved closed closed when received; correcting the
                   -- date received moves that with it. Closed later in the app, it closes then.
                   closed_at = CASE WHEN @Status = 'closed'
                                    THEN CASE WHEN back_entered AND closed_at = received_at THEN @ReceivedAt
                                              ELSE coalesce(closed_at, now()) END END,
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
        // HIST-1: a back-entered inquiry's first status entry is dated with the paper record, so
        // correcting the date received moves it too (and the closure with it, above).
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.inquiry_status_history h
               SET changed_at = i.received_at
              FROM mcm.inquiry i
             WHERE i.id = @Id AND i.back_entered AND h.inquiry_id = i.id AND h.from_status IS NULL
               AND h.changed_at IS DISTINCT FROM i.received_at
            """, new { inquiry.Id }, ct));
        if (before != inquiry.Status)
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.inquiry_status_history (inquiry_id, from_status, to_status, reason, changed_at, changed_by)
                SELECT @Id, @before, @Status, @reason, now(), @userId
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

    // --- The intake form (INQ-13, CASE-1) ---

    private const string AcceptedSql =
        "EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = @inquiryId AND x.decision = 'accept')";

    /// <summary>The form of an inquiry the caller has checked the user may see; null when nothing was entered.</summary>
    internal static async Task<IntakeFormData?> GetIntakeFormAsync(DbSession s, Guid inquiryId, CancellationToken ct)
    {
        var form = await s.Connection.QuerySingleOrDefaultAsync<IntakeFormData>(s.Command($"""
            SELECT f.given_name AS "GivenName", f.middle_name AS "MiddleName", f.family_name AS "FamilyName",
                   f.additional_jurisdictions AS "AdditionalJurisdictions", f.officer_name AS "OfficerName",
                   f.officer_phone AS "OfficerPhone", f.agency_address AS "AgencyAddress", f.ncic_number AS "NcicNumber",
                   f.ncmec_number AS "NcmecNumber", f.vehicle_year AS "VehicleYear", f.vehicle_make AS "VehicleMake",
                   f.vehicle_model AS "VehicleModel", f.vehicle_color AS "VehicleColor", f.vehicle_plate AS "VehiclePlate",
                   f.vehicle_plate_state AS "VehiclePlateState", f.requester_given_name AS "RequesterGivenName",
                   f.requester_family_name AS "RequesterFamilyName", f.requester_address AS "RequesterAddress",
                   f.requester_phone AS "RequesterPhone", f.requester_email AS "RequesterEmail",
                   f.requester_relation AS "RequesterRelation",
                   f.birth_date AS "BirthDate", f.missing_on AS "MissingOn", {AcceptedSql} AS "Locked"
              FROM mcm.inquiry_intake_form f WHERE f.inquiry_id = @inquiryId
            """, new { inquiryId }, ct));
        if (form is null)
            return await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {AcceptedSql}", new { inquiryId }, ct))
                ? new IntakeFormData { Locked = true } : null;
        var details = await s.Connection.QuerySingleAsync<MissingPersonDetails>(s.Command(
            $"SELECT {DetailsSql.Select("f")} FROM mcm.inquiry_intake_form f WHERE f.inquiry_id = @inquiryId", new { inquiryId }, ct));
        var contacts = await s.Connection.QueryAsync<IntakeContactData>(s.Command("""
            SELECT id AS "Id", given_name AS "GivenName", family_name AS "FamilyName", address AS "Address",
                   phone AS "Phone", email AS "Email", relation AS "Relation"
              FROM mcm.inquiry_intake_contact WHERE inquiry_id = @inquiryId ORDER BY created_at, id
            """, new { inquiryId }, ct));
        return form with { Details = details, Contacts = [.. contacts] };
    }

    /// <summary>
    /// The form changes only while the user may edit the inquiry and its intake isn't accepted. The
    /// lock makes an acceptance at the same moment wait, or be seen here.
    /// </summary>
    private static async Task EnsureFormOpenAsync(DbSession s, Guid inquiryId, CancellationToken ct)
    {
        await s.Connection.ExecuteAsync(s.Command("SELECT 1 FROM mcm.inquiry WHERE id = @inquiryId FOR UPDATE", new { inquiryId }, ct));
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_inquiry(@userId, @inquiryId)", new { inquiryId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException(NotEditable);
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {AcceptedSql}", new { inquiryId }, ct)))
            throw new ChangeRefusedException("This intake was accepted and its case is open, so the form stays as it was. Add what's new to the case.");
    }

    public async Task UpsertIntakeFormAsync(Guid inquiryId, IntakeFormData data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureFormOpenAsync(s, inquiryId, ct);
        var args = new DynamicParameters(new
            {
                inquiryId, data.BirthDate, data.MissingOn,
                GivenName = Trim(data.GivenName), MiddleName = Trim(data.MiddleName), FamilyName = Trim(data.FamilyName),
                AdditionalJurisdictions = Trim(data.AdditionalJurisdictions), OfficerName = Trim(data.OfficerName),
                OfficerPhone = Trim(data.OfficerPhone), AgencyAddress = Trim(data.AgencyAddress),
                NcicNumber = Trim(data.NcicNumber), NcmecNumber = Trim(data.NcmecNumber),
                VehicleYear = Trim(data.VehicleYear), VehicleMake = Trim(data.VehicleMake),
                VehicleModel = Trim(data.VehicleModel), VehicleColor = Trim(data.VehicleColor),
                VehiclePlate = Trim(data.VehiclePlate), VehiclePlateState = Trim(data.VehiclePlateState),
                RequesterGivenName = Trim(data.RequesterGivenName), RequesterFamilyName = Trim(data.RequesterFamilyName),
                RequesterAddress = Trim(data.RequesterAddress), RequesterPhone = Trim(data.RequesterPhone),
                RequesterEmail = Trim(data.RequesterEmail), RequesterRelation = Trim(data.RequesterRelation),
            });
        DetailsSql.AddTo(args, data.Details);
        await s.Connection.ExecuteAsync(s.Command($"""
            INSERT INTO mcm.inquiry_intake_form (
                    inquiry_id, birth_date, missing_on,
                    given_name, middle_name, family_name, additional_jurisdictions, officer_name, officer_phone, agency_address,
                    ncic_number, ncmec_number, vehicle_year, vehicle_make, vehicle_model, vehicle_color, vehicle_plate,
                    vehicle_plate_state, requester_given_name, requester_family_name, requester_address, requester_phone,
                    requester_email, requester_relation,
                    {DetailsSql.Columns})
            VALUES (@inquiryId, @BirthDate::date, @MissingOn::date,
                    @GivenName, @MiddleName, @FamilyName, @AdditionalJurisdictions, @OfficerName, @OfficerPhone, @AgencyAddress,
                    @NcicNumber, @NcmecNumber, @VehicleYear, @VehicleMake, @VehicleModel, @VehicleColor, @VehiclePlate,
                    @VehiclePlateState, @RequesterGivenName, @RequesterFamilyName, @RequesterAddress, @RequesterPhone,
                    @RequesterEmail, @RequesterRelation,
                    {DetailsSql.Values})
            ON CONFLICT (inquiry_id) DO UPDATE
               SET birth_date = excluded.birth_date, missing_on = excluded.missing_on,
                   given_name = excluded.given_name, middle_name = excluded.middle_name, family_name = excluded.family_name,
                   additional_jurisdictions = excluded.additional_jurisdictions, officer_name = excluded.officer_name,
                   officer_phone = excluded.officer_phone, agency_address = excluded.agency_address,
                   ncic_number = excluded.ncic_number, ncmec_number = excluded.ncmec_number,
                   vehicle_year = excluded.vehicle_year, vehicle_make = excluded.vehicle_make,
                   vehicle_model = excluded.vehicle_model, vehicle_color = excluded.vehicle_color,
                   vehicle_plate = excluded.vehicle_plate, vehicle_plate_state = excluded.vehicle_plate_state,
                   requester_given_name = excluded.requester_given_name, requester_family_name = excluded.requester_family_name,
                   requester_address = excluded.requester_address, requester_phone = excluded.requester_phone,
                   requester_email = excluded.requester_email, requester_relation = excluded.requester_relation,
                   {DetailsSql.ExcludedAssignments}
            """, args, ct));
        await s.CommitAsync(ct);
    }

    public async Task<Guid> InsertIntakeContactAsync(Guid inquiryId, IntakeContactData contact, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureFormOpenAsync(s, inquiryId, ct);
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.inquiry_intake_contact (inquiry_id, given_name, family_name, address, phone, email, relation)
            VALUES (@inquiryId, @GivenName, @FamilyName, @Address, @Phone, @Email, @Relation)
            RETURNING id
            """, ContactArgs(inquiryId, contact), ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UpdateIntakeContactAsync(Guid inquiryId, IntakeContactData contact, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureFormOpenAsync(s, inquiryId, ct);
        if (await s.Connection.ExecuteAsync(s.Command("""
                UPDATE mcm.inquiry_intake_contact
                   SET given_name = @GivenName, family_name = @FamilyName, address = @Address, phone = @Phone,
                       email = @Email, relation = @Relation
                 WHERE id = @Id AND inquiry_id = @inquiryId
                """, ContactArgs(inquiryId, contact), ct)) != 1)
            throw new RecordNotFoundException("That contact isn't on the form any more.");
        await s.CommitAsync(ct);
    }

    public async Task DeleteIntakeContactAsync(Guid inquiryId, Guid contactId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureFormOpenAsync(s, inquiryId, ct);
        await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.inquiry_intake_contact WHERE id = @contactId AND inquiry_id = @inquiryId", new { contactId, inquiryId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task EnsureSourceNotOnFormAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // An accepted form can't be changed by hand, and its people are on the case: protecting the
        // source takes them off the form here.
        await s.Connection.ExecuteAsync(s.Command($"""
            UPDATE mcm.inquiry_intake_form f
               SET requester_given_name = NULL, requester_family_name = NULL, requester_address = NULL,
                   requester_phone = NULL, requester_email = NULL, requester_relation = NULL
             WHERE f.inquiry_id = @inquiryId AND {AcceptedSql}
               AND EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = @inquiryId AND tp.source_protected)
               AND num_nonnulls(f.requester_given_name, f.requester_family_name, f.requester_address,
                                f.requester_phone, f.requester_email, f.requester_relation) > 0
            """, new { inquiryId }, ct));
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.inquiry_tip tp
                                 JOIN mcm.inquiry_intake_form f ON f.inquiry_id = tp.inquiry_id
                                WHERE tp.inquiry_id = @inquiryId AND tp.source_protected
                                  AND num_nonnulls(f.requester_given_name, f.requester_family_name, f.requester_address,
                                                   f.requester_phone, f.requester_email, f.requester_relation) > 0)
                """, new { inquiryId }, ct)))
            throw new ChangeRefusedException("The source of this inquiry is protected, but everyone who sees it sees its intake form. Clear the person requesting assistance on the form, or unprotect the source on the tip tab.");
        await s.CommitAsync(ct);
    }

    private static object ContactArgs(Guid inquiryId, IntakeContactData contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        if (Trim(contact.GivenName) is null && Trim(contact.FamilyName) is null)
            throw new ChangeRefusedException("Give the permitted contact's name.");
        return new
        {
            contact.Id, inquiryId, GivenName = Trim(contact.GivenName), FamilyName = Trim(contact.FamilyName),
            Address = Trim(contact.Address), Phone = Trim(contact.Phone), Email = Trim(contact.Email), Relation = Trim(contact.Relation),
        };
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<IReadOnlyList<InquiryListItemData>> ListAsync(InquiryListCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var (filter, order) = criteria.Kind switch
        {
            InquiryListKind.Recent => ("TRUE", "i.received_at DESC"),
            InquiryListKind.Unclassified => ("t.code = 'unclassified' AND i.status = 'open'", "i.received_at"),
            InquiryListKind.OpenHelpRequests => ("t.code = 'help_request' AND i.status = 'open'", "i.received_at"),
            InquiryListKind.OpenIntakes => ("""
                t.code = 'intake' AND i.status = 'open'
                AND NOT EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.decision = 'accept')
                """, "i.received_at"),
            InquiryListKind.NewTips => ("""
                t.code = 'tip' AND i.status = 'open' AND mcm.tip_in_window(i.id)
                AND NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = i.id)
                """, "i.recorded_at"),
            InquiryListKind.UnattachedTips => ("""
                t.code = 'tip' AND i.status = 'open' AND NOT mcm.tip_in_window(i.id)
                AND NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = i.id)
                """, "i.recorded_at"),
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

    public async Task<IReadOnlyList<CaseTimelineData>?> GetTimelineAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await CanSeeAsync(s, inquiryId, ct))
        {
            await s.CommitAsync(ct);
            return null;
        }
        // From the records themselves, and for what is only kept as a change (type, verification,
        // protection, attachments) from the change log. A case is named only to those who can see it.
        var rows = await s.Connection.QueryAsync<TimelineRow>(s.Command("""
            WITH tip AS (SELECT id FROM mcm.inquiry_tip WHERE inquiry_id = @inquiryId),
            entries AS (
                SELECT i.recorded_at AS at, 'inquiry' AS kind, 'Recorded: ' || ft.name AS title,
                       NULL::text AS detail, i.recorded_by AS who, NULL::uuid AS link_id, 0 AS ord
                  FROM mcm.inquiry i JOIN mcm.inquiry_type ft ON ft.id = i.first_type_id
                 WHERE i.id = @inquiryId
                UNION ALL
                SELECT h.changed_at, 'status', CASE h.to_status WHEN 'closed' THEN 'Closed' ELSE 'Reopened' END,
                       h.reason, h.changed_by, NULL, 1
                  FROM mcm.inquiry_status_history h
                 WHERE h.inquiry_id = @inquiryId AND h.from_status IS NOT NULL
                UNION ALL
                SELECT x.at, 'type', 'Type changed to: ' || coalesce(t.name, 'another type'),
                       'From: ' || coalesce(f.name, 'another type'), x.user_id, NULL, 2
                  FROM audit.change_log x
                  LEFT JOIN mcm.inquiry_type t ON t.id = (x.new_values ->> 'type_id')::uuid
                  LEFT JOIN mcm.inquiry_type f ON f.id = (x.old_values ->> 'type_id')::uuid
                 WHERE x.table_name = 'mcm.inquiry' AND x.record_id = @inquiryId AND x.operation = 'update'
                   AND x.new_values ? 'type_id'
                UNION ALL
                SELECT x.at, 'verification',
                       'Verification: ' || CASE x.new_values ->> 'verification'
                                               WHEN 'could_not_verify' THEN 'could not be verified'
                                               ELSE x.new_values ->> 'verification' END,
                       NULL, x.user_id, NULL, 3
                  FROM audit.change_log x
                 WHERE x.table_name = 'mcm.inquiry_tip' AND x.record_id IN (SELECT id FROM tip)
                   AND x.new_values ? 'verification'
                   AND (x.operation = 'update' OR x.new_values ->> 'verification' <> 'unverified')
                UNION ALL
                SELECT x.at, 'verification',
                       CASE WHEN (x.new_values ->> 'source_protected')::boolean THEN 'Source protected' ELSE 'Source protection lifted' END,
                       NULL, x.user_id, NULL, 4
                  FROM audit.change_log x
                 WHERE x.table_name = 'mcm.inquiry_tip' AND x.record_id IN (SELECT id FROM tip)
                   AND x.new_values ? 'source_protected'
                   AND (x.operation = 'update' OR (x.new_values ->> 'source_protected')::boolean)
                UNION ALL
                SELECT x.at, 'tip_case',
                       CASE x.operation WHEN 'insert' THEN 'Attached to ' ELSE 'Detached from ' END
                           || CASE WHEN mcm.can_see_case(@userId, c.id) THEN 'case ' || c.number ELSE 'a case' END,
                       NULL, x.user_id, CASE WHEN mcm.can_see_case(@userId, c.id) THEN c.id END, 5
                  FROM audit.change_log x
                  JOIN mcm.case_file c ON c.id = (coalesce(x.new_values, x.old_values) ->> 'case_id')::uuid
                 WHERE x.table_name = 'mcm.tip_case' AND x.operation IN ('insert', 'delete')
                   AND coalesce(x.new_values, x.old_values) ->> 'inquiry_id' = @idText
                UNION ALL
                SELECT a.occurred_at, 'activity', t.name || coalesce(': ' || ag.name, ''), left(a.narrative, 200), a.recorded_by, a.id, 6
                  FROM mcm.activity a
                  JOIN mcm.activity_type t ON t.id = a.type_id
                  LEFT JOIN mcm.organization ag ON ag.id = a.agency_organization_id
                 WHERE a.inquiry_id = @inquiryId
                UNION ALL
                SELECT l.created_at, 'file', 'File added', coalesce(nullif(d.description, ''), d.file_name), l.linked_by, d.id, 7
                  FROM mcm.document_link l JOIN mcm.document d ON d.id = l.document_id
                 WHERE l.inquiry_id = @inquiryId AND mcm.can_see_document(@userId, d.id)
                UNION ALL
                SELECT k.created_at, 'task', 'Task added: ' || k.title, NULL, k.created_by_user, k.id, 8
                  FROM mcm.task k
                 WHERE k.inquiry_id = @inquiryId AND mcm.can_see_task(@userId, k.id)
                UNION ALL
                SELECT k.completed_at, 'task', CASE k.status WHEN 'cancelled' THEN 'Task cancelled: ' ELSE 'Task done: ' END || k.title,
                       left(k.completion_note, 200), k.completed_by, k.id, 9
                  FROM mcm.task k
                 WHERE k.inquiry_id = @inquiryId AND k.completed_at IS NOT NULL AND mcm.can_see_task(@userId, k.id)
                UNION ALL
                SELECT x.referred_on::timestamp AT TIME ZONE 'America/Chicago', 'referral', 'Referred to ' || g.name,
                       left(x.reason, 200), x.recorded_by, x.id, 10
                  FROM mcm.referral x JOIN mcm.organization g ON g.id = x.organization_id
                 WHERE x.inquiry_id = @inquiryId
                UNION ALL
                SELECT h.changed_at, 'referral',
                       'Referral to ' || g.name || ' ' || CASE h.to_status WHEN 'sent' THEN 'sent again' ELSE h.to_status END,
                       left(h.note, 200), h.changed_by, x.id, 11
                  FROM mcm.referral_status_history h
                  JOIN mcm.referral x ON x.id = h.referral_id
                  JOIN mcm.organization g ON g.id = x.organization_id
                 WHERE x.inquiry_id = @inquiryId AND h.from_status IS NOT NULL
            )
            -- By day in America/Chicago; a referral's date (no time) after that day's timed entries.
            SELECT e.at AS "At", (e.ord = 10) AS "DateOnly", e.kind AS "Kind", e.title AS "Title", e.detail AS "Detail",
                   u.display_name AS "Who", e.link_id AS "LinkId"
              FROM entries e LEFT JOIN mcm.app_user u ON u.id = e.who
             ORDER BY (e.at AT TIME ZONE 'America/Chicago')::date, e.ord = 10, e.at, e.ord, e.link_id
            """, new { inquiryId, idText = inquiryId.ToString(), userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new CaseTimelineData(Utc(r.At), r.DateOnly, r.Kind, r.Title, r.Detail, r.Who, r.LinkId))];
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
            i.BackEntered,
        });
        args.Add("userId", userId);
        return args;
    }

    internal static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private sealed class InquiryRow
    {
        public bool BackEntered { get; set; }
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
