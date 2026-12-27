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
        -- TIP-11: a tip passed on says where it went.
        t.name || coalesce(': ' || ag.name, '') AS "TypeName", a.occurred_at AS "OccurredAt", a.duration_minutes AS "DurationMinutes",
        a.narrative AS "Narrative", a.next_steps AS "NextSteps", u.display_name AS "RecordedByName"
        """;

    private const string ListFrom = """
          FROM mcm.activity a
          JOIN mcm.activity_type t ON t.id = a.type_id
          LEFT JOIN mcm.organization ag ON ag.id = a.agency_organization_id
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
                   a.xmin::text::bigint AS "Version", ty.name AS "TypeName",
                   a.interpreter_used AS "InterpreterUsed", a.interpreter_language_id AS "InterpreterLanguageId",
                   l.name AS "InterpreterLanguageName", a.interpreter_person_id AS "InterpreterPersonId",
                   nullif(concat_ws(' ', nullif(ip.given_name, ''), nullif(ip.family_name, '')), '') AS "InterpreterPersonName",
                   a.interpreter_name AS "InterpreterName",
                   a.agency_organization_id AS "AgencyOrganizationId", ag.name AS "AgencyOrganizationName",
                   a.agency_person_id AS "AgencyPersonId",
                   CASE WHEN mcm.can_see_person(@userId, ap.id)
                        THEN nullif(concat_ws(' ', nullif(ap.given_name, ''), nullif(ap.family_name, '')), '') END AS "AgencyPersonName",
                   a.agency_method AS "AgencyMethod", a.agency_reference AS "AgencyReference",
                   coalesce((SELECT tp.source_protected FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = a.inquiry_id), false) AS "SourceProtected"
              FROM mcm.activity a
              JOIN mcm.activity_type ty ON ty.id = a.type_id
              LEFT JOIN mcm.organization ag ON ag.id = a.agency_organization_id
              LEFT JOIN mcm.person ap ON ap.id = a.agency_person_id
              LEFT JOIN mcm.language l ON l.id = a.interpreter_language_id
              LEFT JOIN mcm.person ip ON ip.id = a.interpreter_person_id
              LEFT JOIN mcm.inquiry i ON i.id = a.inquiry_id
              LEFT JOIN mcm.case_file c ON c.id = a.case_id
              LEFT JOIN mcm.app_user u ON u.id = a.recorded_by
             WHERE a.id = @activityId AND mcm.can_see_activity(@userId, a.id)
            """, new { userId = s.UserId, activityId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new ActivityData(row.Id, row.InquiryId, row.CaseId, row.ParentNumber, row.TypeId,
            InquiryDal.Utc(row.OccurredAt), row.DurationMinutes, row.Participants, row.Narrative, row.NextSteps,
            row.InformationSource, row.RecordedByName, row.Version, row.TypeName,
            row.InterpreterUsed
                ? new ActivityInterpreterData(row.InterpreterLanguageId, row.InterpreterPersonId, row.InterpreterName,
                    row.InterpreterLanguageName, row.InterpreterPersonId is null ? null : row.InterpreterPersonName)
                : null,
            row.AgencyOrganizationId is { } agency
                ? new ActivityAgencyData(agency, row.AgencyPersonId, row.AgencyMethod, row.AgencyReference,
                    row.AgencyOrganizationName, row.AgencyPersonId is null ? null : row.AgencyPersonName ?? "(not shown)")
                : null,
            row.SourceProtected);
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
        await CheckInterpreterAsync(s, activity.Interpreter, null, ct);
        activity = await CheckAgencyAsync(s, activity, null, ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<InsertRow>(s.Command("""
            INSERT INTO mcm.activity (inquiry_id, case_id, type_id, occurred_at, duration_minutes, participants,
                                      narrative, next_steps, information_source, recorded_by,
                                      interpreter_used, interpreter_language_id, interpreter_person_id, interpreter_name,
                                      agency_organization_id, agency_person_id, agency_method, agency_reference)
            SELECT @InquiryId, @CaseId, @TypeId, @OccurredAt, @DurationMinutes, @Participants,
                   @Narrative, @NextSteps, @InformationSource, @userId,
                   @InterpreterUsed, @InterpreterLanguageId, @InterpreterPersonId, @InterpreterName,
                   @AgencyOrganizationId, @AgencyPersonId, @AgencyMethod, @AgencyReference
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
        // Only for an activity the user may change: the check reads the stored interpreter.
        if (stored is not null)
        {
            await CheckInterpreterAsync(s, activity.Interpreter, activity.Id, ct);
            activity = await CheckAgencyAsync(s, activity, activity.Id, ct);
        }
        // The inquiry or case an activity belongs to never changes.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.activity
               SET type_id = @TypeId, occurred_at = @OccurredAt, duration_minutes = @DurationMinutes,
                   participants = @Participants, narrative = @Narrative, next_steps = @NextSteps,
                   information_source = @InformationSource, interpreter_used = @InterpreterUsed,
                   interpreter_language_id = @InterpreterLanguageId, interpreter_person_id = @InterpreterPersonId,
                   interpreter_name = @InterpreterName, agency_organization_id = @AgencyOrganizationId,
                   agency_person_id = @AgencyPersonId, agency_method = @AgencyMethod, agency_reference = @AgencyReference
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

    public async Task<IReadOnlyList<ActivityListItemData>> ListForCaseAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ListRow>(s.Command($"""
            SELECT {ListColumns}
            {ListFrom}
             WHERE a.case_id = @caseId AND mcm.can_see_activity(@userId, a.id)
             ORDER BY a.occurred_at DESC, a.id DESC
            """, new { userId = s.UserId, caseId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<LookupData>> ListInterpretersAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't record activities.");
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')
                       || ' (' || string_agg(l.name, ', ' ORDER BY l.name) || ')' AS "Name",
                   NULL::text AS "Code"
              FROM mcm.person p
              JOIN mcm.person_language pl ON pl.person_id = p.id AND pl.can_interpret
              JOIN mcm.language l ON l.id = pl.language_id AND NOT l.retired
             WHERE p.merged_into IS NULL AND mcm.is_team_person(p.id)
             GROUP BY p.id
             ORDER BY p.family_name, p.given_name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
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
                        -- TIP-2: not a protected tip's activities for one who can't see its source.
                        WHERE (x.caller_person_id = @personId AND mcm.can_see_tip_source(@userId, x.id))
                           OR h.subject_person_id = @personId)
               AND mcm.can_see_inquiry(@userId, a.inquiry_id)
             ORDER BY a.occurred_at DESC, a.id DESC
             LIMIT @limit
            """, new { userId = s.UserId, personId, limit }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<LookupData>> ListTypesAsync(bool forCase = false, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT id AS "Id", name AS "Name", code AS "Code" FROM mcm.activity_type
             -- For inquiries: a type that needs signed consent is recorded only on a case (CASE-28).
             WHERE NOT retired AND (@forCase OR consent_service_id IS NULL) ORDER BY sort_order, name
            """, new { forCase }, ct));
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
            InterpreterUsed = a.Interpreter is not null,
            InterpreterLanguageId = a.Interpreter?.LanguageId,
            InterpreterPersonId = a.Interpreter?.PersonId,
            InterpreterName = a.Interpreter?.PersonId is null && !string.IsNullOrWhiteSpace(a.Interpreter?.Name) ? a.Interpreter.Name.Trim() : null,
            AgencyOrganizationId = a.Agency?.OrganizationId,
            AgencyPersonId = a.Agency?.PersonId,
            AgencyMethod = string.IsNullOrWhiteSpace(a.Agency?.Method) ? null : a.Agency.Method,
            AgencyReference = string.IsNullOrWhiteSpace(a.Agency?.Reference) ? null : a.Agency.Reference.Trim(),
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
        public bool InterpreterUsed { get; set; }
        public Guid? InterpreterLanguageId { get; set; }
        public string? InterpreterLanguageName { get; set; }
        public Guid? InterpreterPersonId { get; set; }
        public string? InterpreterPersonName { get; set; }
        public string? InterpreterName { get; set; }
        public Guid? AgencyOrganizationId { get; set; }
        public string? AgencyOrganizationName { get; set; }
        public Guid? AgencyPersonId { get; set; }
        public string? AgencyPersonName { get; set; }
        public string? AgencyMethod { get; set; }
        public string? AgencyReference { get; set; }
        public bool SourceProtected { get; set; }
    }

    /// <summary>
    /// A team interpreter is someone on MCM's team; a language is one on the list (a retired one
    /// only if the activity already had it).
    /// </summary>
    private static async Task CheckInterpreterAsync(DbSession s, ActivityInterpreterData? interpreter, Guid? activityId, CancellationToken ct)
    {
        if (interpreter is null)
            return;
        if (interpreter.PersonId is { } person && !await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT (mcm.is_team_person(@person)
                        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @person AND p.merged_into IS NULL))
                    OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.interpreter_person_id = @person)
                """, new { person, activityId }, ct)))
            throw new ChangeRefusedException("Choose a team member from the list, or name an outside interpreter.");
        if (interpreter.LanguageId is { } language && !await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.language WHERE id = @language AND NOT retired)
                    OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.interpreter_language_id = @language)
                """, new { language, activityId }, ct)))
            throw new ChangeRefusedException("Choose a language from the list.");
    }

    /// <summary>
    /// A "passed to agency" activity names an agency from the organization list (a retired one
    /// only if the activity already had it) and, optionally, someone connected to it (TIP-3).
    /// Any other type has no agency: whatever was entered for one is dropped.
    /// </summary>
    private static async Task<ActivityData> CheckAgencyAsync(DbSession s, ActivityData activity, Guid? activityId, CancellationToken ct)
    {
        var isAgency = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.activity_type WHERE id = @TypeId AND code = 'passed_to_agency')",
            new { activity.TypeId }, ct));
        if (!isAgency)
            return activity with { Agency = null };
        if (activity.Agency is not { } agency)
            throw new ChangeRefusedException("Choose the agency the tip was passed to.");
        if (agency.Method is { } method && !AgencyMethods.Contains(method))
            throw new ChangeRefusedException("Choose how it was passed on.");
        var ok = await s.Connection.QuerySingleAsync<AgencyCheckRow>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.organization g WHERE g.id = @OrganizationId AND NOT g.retired)
                       OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.agency_organization_id = @OrganizationId) AS "Organization",
                   @PersonId::uuid IS NULL
                       OR EXISTS (SELECT 1 FROM mcm.person_organization o JOIN mcm.person p ON p.id = o.person_id
                                   WHERE o.person_id = @PersonId AND o.organization_id = @OrganizationId AND p.merged_into IS NULL
                                     AND (o.to_on IS NULL OR o.to_on >= mcm.local_today()) AND mcm.can_see_person(@userId, p.id))
                       OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.agency_person_id = @PersonId
                                     AND a.agency_organization_id = @OrganizationId) AS "Contact"
            """, new { agency.OrganizationId, agency.PersonId, activityId, userId = s.UserId }, ct));
        if (!ok.Organization)
            throw new ChangeRefusedException("Choose the agency from the organization list.");
        if (!ok.Contact)
            throw new ChangeRefusedException("The person spoken to must be someone connected to that agency.");
        return activity;
    }

    /// <summary>How a tip was passed to an agency (TIP-3).</summary>
    public static readonly IReadOnlySet<string> AgencyMethods = new HashSet<string>(StringComparer.Ordinal) { "phone", "email", "online_form", "in_person" };

    public async Task<IReadOnlyList<LookupData>> ListAgencyChoicesAsync(Guid? activityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't record activities.");
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT g.id AS "Id", g.name AS "Name", NULL::text AS "Code"
              FROM mcm.organization g
             WHERE NOT g.retired
                OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.agency_organization_id = g.id
                              AND mcm.can_see_activity(@userId, a.id))
             ORDER BY lower(g.name)
            """, new { activityId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListAgencyContactsAsync(Guid organizationId, Guid? activityId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new RecordNotFoundException("You can't record activities.");
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')
                       || coalesce(' (' || nullif(string_agg(DISTINCT o.title, ', ')
                                                      FILTER (WHERE o.to_on IS NULL OR o.to_on >= mcm.local_today()), '') || ')', '') AS "Name",
                   NULL::text AS "Code"
              FROM mcm.person p
              JOIN mcm.person_organization o ON o.person_id = p.id AND o.organization_id = @organizationId
             WHERE p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
               AND ((o.to_on IS NULL OR o.to_on >= mcm.local_today())
                    OR EXISTS (SELECT 1 FROM mcm.activity a WHERE a.id = @activityId AND a.agency_person_id = p.id
                                  AND mcm.can_see_activity(@userId, a.id)))
             GROUP BY p.id
             ORDER BY p.family_name, p.given_name
            """, new { organizationId, activityId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private sealed class AgencyCheckRow
    {
        public bool Organization { get; set; }
        public bool Contact { get; set; }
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

        if (caseId is { } id && await ConsentChecks.CoveredAsync(s, id, service.Id, ct))
            return;
        throw new ChangeRefusedException(caseId is null
            ? $"{service.Name} needs a case with a signed consent form, so it isn't recorded on an inquiry (CASE-28)."
            : $"No signed and validated consent form covering {service.Name.ToLowerInvariant()} is on file for this case, so it can't be recorded (CASE-28).");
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
