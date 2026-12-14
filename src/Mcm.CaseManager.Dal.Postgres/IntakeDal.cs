using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class IntakeDal(DbSessionFactory sessions) : IIntakeDal
{
    private const string CanRecordSql = "SELECT mcm.user_has_role(@userId, 'intake')";

    public async Task<IntakeInquiryData?> GetInquiryAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<InquiryRow>(s.Command("""
            SELECT i.id AS "Id", i.number AS "Number", t.code = 'help_request' AS "IsHelpRequest",
                   i.about_name AS "AboutName", i.police_agency AS "PoliceAgency",
                   i.police_case_number AS "PoliceCaseNumber",
                   EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.decision = 'accept') AS "HasAcceptedIntake"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE i.id = @inquiryId AND mcm.can_see_inquiry(@userId, i.id)
            """, new { inquiryId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new IntakeInquiryData(row.Id, row.Number, row.IsHelpRequest, row.AboutName,
            row.PoliceAgency, row.PoliceCaseNumber, row.HasAcceptedIntake);
    }

    public async Task<IntakeResult> RecordAsync(IntakeData intake, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(intake);
        var reason = Trim(intake.Reason) ?? throw new ChangeRefusedException("Give the reason for the decision.");
        var referredTo = Trim(intake.ReferredTo);
        if (intake.Decision is not (IntakeDecisions.Accept or IntakeDecisions.Decline or IntakeDecisions.Refer))
            throw new ChangeRefusedException("Choose accept, decline or refer.");
        if (intake.Decision == IntakeDecisions.Refer && referredTo is null)
            throw new ChangeRefusedException("Say who it was referred to.");
        if (intake.Decision == IntakeDecisions.Accept)
            CaseDal.CheckDates(intake.MissingSince, intake.ReportedOn, null);

        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(CanRecordSql, new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the intake team records intakes.");
        // One decision at a time per inquiry, so it can't be accepted twice.
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT pg_advisory_xact_lock(hashtextextended('mcm.intake:' || @id::text, 0))", new { id = intake.InquiryId }, ct));
        var inquiry = await s.Connection.QuerySingleOrDefaultAsync<InquiryRow>(s.Command("""
            SELECT i.id AS "Id", i.number AS "Number", t.code = 'help_request' AS "IsHelpRequest",
                   EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.decision = 'accept') AS "HasAcceptedIntake"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE i.id = @id AND mcm.can_see_inquiry(@userId, i.id)
            """, new { id = intake.InquiryId, userId = s.UserId }, ct))
            ?? throw new RecordNotFoundException("That inquiry doesn't exist, or you can't see it.");
        if (!inquiry.IsHelpRequest)
            throw new ChangeRefusedException("An intake starts from a help request (INQ-6).");

        Guid? caseId = null;
        string? caseNumber = null;
        if (intake.Decision == IntakeDecisions.Accept)
        {
            if (inquiry.HasAcceptedIntake)
                throw new ChangeRefusedException("This help request already opened a case.");
            if (intake.OpeningCategoryId is not { } category || !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.case_category WHERE id = @category AND NOT retired)", new { category }, ct)))
                throw new ChangeRefusedException("Choose the case's category (CASE-12).");
            (caseId, caseNumber) = await OpenCaseAsync(s, category, intake.MissingSince, intake.ReportedOn, ct);
            await CarryOverAsync(s, intake.InquiryId, caseId.Value, ct);
        }

        var intakeId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.intake (inquiry_id, decision, reason, assessment, referred_to, case_id, recorded_by)
            VALUES (@inquiryId, @decision, @reason, @assessment, @referredTo, @caseId, @userId)
            RETURNING id
            """, new
        {
            inquiryId = intake.InquiryId,
            decision = intake.Decision,
            reason,
            assessment = Trim(intake.Assessment),
            referredTo = intake.Decision == IntakeDecisions.Refer ? referredTo : null,
            caseId,
            userId = s.UserId,
        }, ct));
        await s.CommitAsync(ct);
        return new IntakeResult(intakeId, caseId, caseNumber);
    }

    /// <summary>
    /// Opens a case numbered YY-MMDD-NN for today in MCM's time zone (CASE-2). Numbers are given
    /// out one at a time, as one more than the day's highest, so two cases opened at once can't
    /// get the same one and a missing number is never reused; past 99 the last part grows.
    /// </summary>
    private static async Task<(Guid Id, string Number)> OpenCaseAsync(
        DbSession s, Guid category, DateOnly? missingSince, DateOnly? reportedOn, CancellationToken ct)
    {
        await s.Connection.ExecuteAsync(s.Command("SELECT pg_advisory_xact_lock(hashtext('mcm.case.number'))", null, ct));
        var now = DateTimeOffset.UtcNow;
        var prefix = McmTime.ToLocal(now).ToString("yy-MMdd", System.Globalization.CultureInfo.InvariantCulture);
        var last = await s.Connection.ExecuteScalarAsync<int>(s.Command("""
            SELECT coalesce(max(split_part(number, '-', 3)::int), 0) FROM mcm.case_file
             WHERE number ~ ('^' || @prefix || '-[0-9]{2,}$')
            """, new { prefix }, ct));
        var number = $"{prefix}-{last + 1:00}";
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.case_file (number, status, opened_at, opening_category_id, current_category_id, missing_since, reported_on)
            VALUES (@number, 'open', @now, @category, @category, @missingSince, @reportedOn)
            RETURNING id
            """, new { number, now = now.UtcDateTime, category, missingSince, reportedOn }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_by)
            VALUES (@id, NULL, 'open', 'Accepted at intake', @userId)
            """, new { id, userId = s.UserId }, ct));
        return (id, number);
    }

    /// <summary>
    /// What the help request already knows goes on the new case: its subject as the subject, the
    /// caller (when linked to a person) as the reporting party (CASE-4), and the police case number
    /// as the law-enforcement reference (INQ-6, CASE-6).
    /// </summary>
    private static async Task CarryOverAsync(DbSession s, Guid inquiryId, Guid caseId, CancellationToken ct)
    {
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_participant (case_id, person_id, role)
            SELECT @caseId, h.subject_person_id, 'subject'
              FROM mcm.inquiry_help_request h
              JOIN mcm.person p ON p.id = h.subject_person_id AND p.merged_into IS NULL
             WHERE h.inquiry_id = @inquiryId
            """, new { caseId, inquiryId }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_participant (case_id, person_id, role)
            SELECT @caseId, i.caller_person_id, 'reporting_party'
              FROM mcm.inquiry i
              JOIN mcm.person p ON p.id = i.caller_person_id AND p.merged_into IS NULL
             WHERE i.id = @inquiryId
               -- TIP-2: a protected source never becomes a named participant.
               AND NOT EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = i.id AND tp.source_protected)
            ON CONFLICT (case_id, person_id, role) DO NOTHING
            """, new { caseId, inquiryId }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.external_reference (case_id, kind, agency, reference_number)
            SELECT @caseId, 'law_enforcement', nullif(btrim(i.police_agency), ''), left(btrim(i.police_case_number), 100)
              FROM mcm.inquiry i
             WHERE i.id = @inquiryId AND btrim(coalesce(i.police_case_number, '')) <> ''
            """, new { caseId, inquiryId }, ct));
    }

    public async Task<IReadOnlyList<IntakeSummaryData>> ListForInquiryAsync(Guid inquiryId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<SummaryRow>(s.Command("""
            SELECT x.id AS "Id", x.assessed_at AS "AssessedAt", x.decision AS "Decision", x.reason AS "Reason",
                   x.assessment AS "Assessment", x.referred_to AS "ReferredTo", u.display_name AS "RecordedBy",
                   -- The number says a case was opened; the link only for those who can see the case (CASE-8).
                   CASE WHEN mcm.can_see_case(@userId, c.id) THEN x.case_id END AS "CaseId", c.number AS "CaseNumber"
              FROM mcm.intake x
              JOIN mcm.inquiry i ON i.id = x.inquiry_id
              LEFT JOIN mcm.app_user u ON u.id = x.recorded_by
              LEFT JOIN mcm.case_file c ON c.id = x.case_id
             WHERE x.inquiry_id = @inquiryId AND mcm.can_see_inquiry(@userId, i.id)
             ORDER BY x.assessed_at, x.id
            """, new { inquiryId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new IntakeSummaryData(r.Id, r.AssessedAt, r.Decision, r.Reason, r.Assessment,
            r.ReferredTo, r.RecordedBy, r.CaseId, r.CaseNumber))];
    }

    public async Task<IReadOnlyList<CategoryChoiceData>> ListCategoriesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<CategoryRow>(s.Command("""
            SELECT id AS "Id", name AS "Name", definition AS "Definition" FROM mcm.case_category
             WHERE NOT retired ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new CategoryChoiceData(r.Id, r.Name, r.Definition))];
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class InquiryRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public bool IsHelpRequest { get; set; }
        public string? AboutName { get; set; }
        public string? PoliceAgency { get; set; }
        public string? PoliceCaseNumber { get; set; }
        public bool HasAcceptedIntake { get; set; }
    }

    private sealed class SummaryRow
    {
        public Guid Id { get; set; }
        public DateTime AssessedAt { get; set; }
        public string Decision { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string? Assessment { get; set; }
        public string? ReferredTo { get; set; }
        public string? RecordedBy { get; set; }
        public Guid? CaseId { get; set; }
        public string? CaseNumber { get; set; }
    }

    private sealed class CategoryRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Definition { get; set; }
    }
}
