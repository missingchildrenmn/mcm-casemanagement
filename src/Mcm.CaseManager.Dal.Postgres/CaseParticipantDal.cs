using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class CaseParticipantDal(DbSessionFactory sessions) : ICaseParticipantDal
{
    private const string NameSql = "concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, ''))";

    private const string ParticipantSql = $"""
        SELECT cp.id AS "Id", cp.case_id AS "CaseId", cp.person_id AS "PersonId", {NameSql} AS "PersonName",
               p.birth_date AS "BirthDate", p.birth_year AS "BirthYear", cp.role AS "Role", cp.from_on AS "FromOn",
               cp.to_on AS "ToOn", cp.notes AS "Notes", cp.is_tip_contact AS "IsTipContact", cp.age_group AS "AgeGroup",
               cp.age_group_reason AS "AgeGroupReason", u.display_name AS "AgeGroupSetBy", cp.age_group_set_at AS "AgeGroupSetAt",
               cp.xmin::text::bigint AS "Version",
               -- Adult or minor is worked out as of the day they went missing, or the day the case opened (CASE-18).
               coalesce(c.missing_since, (c.opened_at AT TIME ZONE 'America/Chicago')::date) AS "AgeOnDate",
               mcm.shows_do_not_disclose(@userId, p.id) AS "DoNotDisclose"
          FROM mcm.case_participant cp
          JOIN mcm.case_file c ON c.id = cp.case_id
          JOIN mcm.person p ON p.id = cp.person_id
          LEFT JOIN mcm.app_user u ON u.id = cp.age_group_set_by
         WHERE cp.case_id = @caseId AND mcm.can_see_case(@userId, cp.case_id)
        """;

    public async Task<IReadOnlyList<CaseParticipantData>> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ParticipantRow>(s.Command(
            ParticipantSql + " ORDER BY cp.role = 'subject' DESC, p.family_name, p.given_name, cp.id",
            new { caseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<CaseParticipantData?> GetAsync(Guid caseId, Guid participantId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ParticipantRow>(s.Command(
            ParticipantSql + " AND cp.id = @participantId", new { caseId, participantId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> AddAsync(CaseParticipantUpdate participant, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(participant);
        Check(participant);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, participant.CaseId, ct);
        // Only someone whose client side the user may see (TEAM-9, TEAM-11).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @PersonId AND merged_into IS NULL)
                   AND mcm.can_see_client_data(@userId, @PersonId)
                """, new { participant.PersonId, userId = s.UserId }, ct)))
            throw new ChangeRefusedException("That person doesn't exist, or you can't add them.");
        // Adding someone who uses the app hides the case from them (TEAM-11), so only a Director
        // does it, and never so that no Director can see the case.
        var linkedUsers = (await s.Connection.QueryAsync<Guid>(s.Command(
            "SELECT id FROM mcm.app_user WHERE person_id = @PersonId", participant, ct))).ToList();
        if (linkedUsers.Count > 0)
        {
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
                throw new ChangeRefusedException("They use this app, so only a Director can add them to a case (TEAM-11).");
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                    SELECT EXISTS (
                        SELECT 1 FROM mcm.app_user u
                         WHERE u.status = 'active' AND mcm.user_has_role(u.id, 'director')
                           AND NOT (u.id = ANY(@linkedUsers)) AND NOT mcm.is_case_participant(u.id, @CaseId))
                    """, new { linkedUsers = linkedUsers.ToArray(), participant.CaseId }, ct)))
                throw new ChangeRefusedException("Adding them would leave no Director who can see this case.");
        }
        await CheckRoleAndAgeAsync(s, participant, ct);
        await CheckTipContactAsync(s, participant, null, ct);
        var row = await s.Connection.QuerySingleAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.case_participant (case_id, person_id, role, from_on, to_on, notes, is_tip_contact,
                                              age_group, age_group_reason, age_group_set_by, age_group_set_at)
            VALUES (@CaseId, @PersonId, @Role, @FromOn, @ToOn, @Notes, @IsTipContact,
                    @AgeGroup, @AgeGroupReason, CASE WHEN @AgeGroup IS NULL THEN NULL ELSE @userId END,
                    CASE WHEN @AgeGroup IS NULL THEN NULL ELSE now() END)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Parameters(participant, s.UserId), ct));
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(CaseParticipantUpdate participant, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(participant);
        Check(participant);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, participant.CaseId, ct);
        var current = await s.Connection.QuerySingleOrDefaultAsync<CurrentRow>(s.Command(
            "SELECT person_id AS \"PersonId\", is_tip_contact AS \"IsTipContact\", role AS \"Role\" FROM mcm.case_participant WHERE id = @Id AND case_id = @CaseId",
            participant, ct))
            ?? throw new RecordNotFoundException("That participant isn't on this case any more.");
        var personId = current.PersonId;
        await CheckRoleAndAgeAsync(s, participant with { PersonId = personId }, ct);
        await CheckTipContactAsync(s, participant with { PersonId = personId }, current, ct);
        await EnsureKeepsConsentPeopleAsync(s, participant.CaseId, participant.Id, participant.Role, ct);
        // A hand-set age group decides who is an adult (CASE-18), and so which forms count.
        var before = await ConsentChecks.CoveredServicesAsync(s, participant.CaseId, ct);
        // The person and the case stay as they are: a different person is a new participant.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.case_participant
               SET role = @Role, from_on = @FromOn, to_on = @ToOn, notes = @Notes, is_tip_contact = @IsTipContact,
                   age_group = @AgeGroup, age_group_reason = @AgeGroupReason,
                   age_group_set_by = CASE WHEN @AgeGroup IS NULL THEN NULL
                                           WHEN age_group IS NOT DISTINCT FROM @AgeGroup AND age_group_reason IS NOT DISTINCT FROM @AgeGroupReason
                                           THEN age_group_set_by ELSE @userId END,
                   age_group_set_at = CASE WHEN @AgeGroup IS NULL THEN NULL
                                           WHEN age_group IS NOT DISTINCT FROM @AgeGroup AND age_group_reason IS NOT DISTINCT FROM @AgeGroupReason
                                           THEN age_group_set_at ELSE now() END
             WHERE id = @Id AND case_id = @CaseId AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Parameters(participant, s.UserId), ct));
        if (version is null)
        {
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.case_participant WHERE id = @Id AND case_id = @CaseId)", participant, ct)))
                throw new RecordNotFoundException("That participant isn't on this case any more.");
            throw new ConcurrencyException("Someone else saved this participant after you opened it. Reload to see their changes, then make yours again.");
        }
        await ConsentChecks.TakeDownLostAsync(s, participant.CaseId, before, "A consent form no longer counts after the person's age group changed (CASE-30).", ct);
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task RemoveAsync(Guid caseId, Guid participantId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, caseId, ct);
        await EnsureKeepsConsentPeopleAsync(s, caseId, participantId, null, ct);
        // BGC-1: findings belong to the participation; it stays while it has any. The lock makes a
        // finding being saved at the same moment wait, or be seen here.
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT 1 FROM mcm.case_participant WHERE id = @participantId FOR UPDATE", new { participantId }, ct));
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.background_finding WHERE case_participant_id = @participantId)", new { participantId }, ct)))
            throw new ChangeRefusedException("This person has background findings on this case, so they stay on it. Set an end date on their part instead.");
        var removed = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.case_participant WHERE id = @participantId AND case_id = @caseId", new { participantId, caseId }, ct));
        if (removed == 0)
            throw new RecordNotFoundException("That participant isn't on this case any more.");
        await s.CommitAsync(ct);
    }

    // --- External references (CASE-6) ---

    private const string ReferenceSql = """
        SELECT r.id AS "Id", r.case_id AS "CaseId", r.kind AS "Kind", r.agency AS "Agency",
               r.reference_number AS "ReferenceNumber", r.notes AS "Notes", r.xmin::text::bigint AS "Version"
          FROM mcm.external_reference r
         WHERE r.case_id = @caseId AND mcm.can_see_case(@userId, r.case_id)
        """;

    public async Task<IReadOnlyList<ExternalReferenceData>> ListReferencesAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ReferenceRow>(s.Command(
            ReferenceSql + " ORDER BY array_position(ARRAY['law_enforcement','ncic','ncmec','namus','other'], r.kind), r.id",
            new { caseId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<ExternalReferenceData?> GetReferenceAsync(Guid caseId, Guid referenceId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ReferenceRow>(s.Command(
            ReferenceSql + " AND r.id = @referenceId", new { caseId, referenceId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> AddReferenceAsync(ExternalReferenceUpdate reference, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var clean = Check(reference);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, reference.CaseId, ct);
        var row = await s.Connection.QuerySingleAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.external_reference (case_id, kind, agency, reference_number, notes)
            VALUES (@CaseId, @Kind, @Agency, @ReferenceNumber, @Notes)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, clean, ct));
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateReferenceAsync(ExternalReferenceUpdate reference, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var clean = Check(reference);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, reference.CaseId, ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.external_reference
               SET kind = @Kind, agency = @Agency, reference_number = @ReferenceNumber, notes = @Notes
             WHERE id = @Id AND case_id = @CaseId AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, clean, ct));
        if (version is null)
        {
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.external_reference WHERE id = @Id AND case_id = @CaseId)", clean, ct)))
                throw new RecordNotFoundException("That reference isn't on this case any more.");
            throw new ConcurrencyException("Someone else saved this reference after you opened it. Reload to see their changes, then make yours again.");
        }
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task RemoveReferenceAsync(Guid caseId, Guid referenceId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, caseId, ct);
        var removed = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.external_reference WHERE id = @referenceId AND case_id = @caseId", new { referenceId, caseId }, ct));
        if (removed == 0)
            throw new RecordNotFoundException("That reference isn't on this case any more.");
        await s.CommitAsync(ct);
    }

    // --- Missing-person profile (CASE-5) ---

    public async Task<MissingPersonProfileData?> GetProfileAsync(Guid caseId, Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<ProfileRow>(s.Command($"""
            SELECT m.id AS "Id", p.id AS "PersonId", {NameSql} AS "PersonName",
                   -- A first profile on this case starts from the description in their latest profile on
                   -- another case the user may see; last seen and circumstances start empty.
                   CASE WHEN m.id IS NULL THEN prev.height ELSE m.height END AS "Height",
                   CASE WHEN m.id IS NULL THEN prev.weight ELSE m.weight END AS "Weight",
                   CASE WHEN m.id IS NULL THEN prev.build ELSE m.build END AS "Build",
                   CASE WHEN m.id IS NULL THEN prev.hair ELSE m.hair END AS "Hair",
                   CASE WHEN m.id IS NULL THEN prev.eyes ELSE m.eyes END AS "Eyes",
                   CASE WHEN m.id IS NULL THEN prev.distinguishing_features ELSE m.distinguishing_features END AS "DistinguishingFeatures",
                   CASE WHEN m.id IS NULL THEN prev.risk_notes ELSE m.risk_notes END AS "RiskNotes",
                   m.last_seen_at AS "LastSeenAt", m.last_seen_location AS "LastSeenLocation",
                   m.circumstances AS "Circumstances", mcm.can_edit_case(@userId, @caseId) AS "CanEdit",
                   m.id IS NULL AND prev.id IS NOT NULL AS "FromEarlierCase",
                   coalesce(m.xmin::text::bigint, 0) AS "Version"
              FROM mcm.person p
              LEFT JOIN mcm.missing_person_profile m ON m.person_id = p.id AND m.case_id = @caseId
              LEFT JOIN LATERAL (
                  SELECT o.* FROM mcm.missing_person_profile o
                   WHERE o.person_id = p.id AND o.case_id <> @caseId AND mcm.can_see_case(@userId, o.case_id)
                   ORDER BY o.updated_at DESC LIMIT 1) prev ON true
             WHERE p.id = @personId AND mcm.can_see_case(@userId, @caseId)
               AND EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = @caseId AND cp.person_id = p.id AND cp.role = 'subject')
            """, new { caseId, personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new MissingPersonProfileData(row.Id, row.PersonId, row.PersonName, row.Height, row.Weight,
            row.Build, row.Hair, row.Eyes, row.DistinguishingFeatures, row.RiskNotes, Utc(row.LastSeenAt), row.LastSeenLocation,
            row.Circumstances, row.CanEdit, row.FromEarlierCase, row.Version);
    }

    public async Task<(Guid Id, long Version)> SaveProfileAsync(MissingPersonProfileUpdate profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.LastSeenAt > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new ChangeRefusedException("The last-seen time can't be in the future.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, profile.CaseId, ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.case_participant WHERE case_id = @CaseId AND person_id = @PersonId AND role = 'subject')
                """, profile, ct)))
            throw new ChangeRefusedException("A profile is for one of the case's subjects (CASE-5).");
        var values = new
        {
            profile.CaseId,
            profile.PersonId,
            Height = Trim(profile.Height),
            Weight = Trim(profile.Weight),
            Build = Trim(profile.Build),
            Hair = Trim(profile.Hair),
            Eyes = Trim(profile.Eyes),
            DistinguishingFeatures = Trim(profile.DistinguishingFeatures),
            RiskNotes = Trim(profile.RiskNotes),
            LastSeenAt = profile.LastSeenAt?.UtcDateTime,
            LastSeenLocation = Trim(profile.LastSeenLocation),
            Circumstances = Trim(profile.Circumstances),
            profile.Version,
        };
        IdVersionRow? row;
        if (profile.Version is null)
        {
            // A new profile; if someone else added one meanwhile, the unique case and person make this a conflict.
            row = await s.Connection.QuerySingleOrDefaultAsync<IdVersionRow>(s.Command("""
                INSERT INTO mcm.missing_person_profile (case_id, person_id, height, weight, build, hair, eyes, distinguishing_features,
                                                       risk_notes, last_seen_at, last_seen_location, circumstances)
                VALUES (@CaseId, @PersonId, @Height, @Weight, @Build, @Hair, @Eyes, @DistinguishingFeatures,
                        @RiskNotes, @LastSeenAt, @LastSeenLocation, @Circumstances)
                ON CONFLICT (case_id, person_id) DO NOTHING
                RETURNING id AS "Id", xmin::text::bigint AS "Version"
                """, values, ct));
        }
        else
        {
            row = await s.Connection.QuerySingleOrDefaultAsync<IdVersionRow>(s.Command("""
                UPDATE mcm.missing_person_profile
                   SET height = @Height, weight = @Weight, build = @Build, hair = @Hair, eyes = @Eyes,
                       distinguishing_features = @DistinguishingFeatures, risk_notes = @RiskNotes, last_seen_at = @LastSeenAt,
                       last_seen_location = @LastSeenLocation, circumstances = @Circumstances
                 WHERE case_id = @CaseId AND person_id = @PersonId AND xmin::text::bigint = @Version
                RETURNING id AS "Id", xmin::text::bigint AS "Version"
                """, values, ct));
        }
        if (row is null)
            throw new ConcurrencyException("Someone else saved this profile after you opened it. Reload to see their changes, then make yours again.");
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    // --- A person's cases (HOME-1, HOME-3) ---

    public async Task<PersonCasesData> ListForPersonAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // Only for those who may see the person's client side: never for MCM's own people
        // (TEAM-9) or for the user's own record (TEAM-11).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_client_data(@userId, @personId)", new { personId, userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return new PersonCasesData([], 0);
        }
        var rows = (await s.Connection.QueryAsync<PersonCaseRow>(s.Command("""
            SELECT c.id AS "CaseId", c.number AS "Number", c.status AS "Status",
                   string_agg(cp.role, ',' ORDER BY cp.role) AS "Roles",
                   mcm.can_see_case(@userId, c.id) AS "Visible",
                   (SELECT u.display_name FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL) AS "LeadName"
              FROM mcm.case_participant cp
              JOIN mcm.case_file c ON c.id = cp.case_id
             WHERE cp.person_id = @personId
             GROUP BY c.id
             ORDER BY c.opened_at DESC
            """, new { personId, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        return new PersonCasesData(
            [.. rows.Where(r => r.Visible).Select(r => new PersonCaseData(r.CaseId, r.Number, r.Status, r.Roles, r.LeadName))],
            rows.Count(r => !r.Visible));
    }

    // --- Helpers ---

    /// <summary>
    /// A consent form (PER-9) names a subject of the case and someone else on it who signed: while
    /// the form stands, neither leaves that place (removed, or the role changed), so a form never
    /// comes to count for, or be signed by, someone the case no longer shows in that role.
    /// </summary>
    /// <param name="newRole">The role being saved, or null when the participant is being removed.</param>
    private static async Task EnsureKeepsConsentPeopleAsync(DbSession s, Guid caseId, Guid participantId, string? newRole, CancellationToken ct)
    {
        // Waits for a form being saved with this person, then sees it.
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT 1 FROM mcm.case_participant WHERE id = @participantId AND case_id = @caseId FOR UPDATE", new { participantId, caseId }, ct));
        var row = await s.Connection.QuerySingleOrDefaultAsync<ConsentPeopleRow>(s.Command("""
            SELECT cp.role AS "Role",
                   EXISTS (SELECT 1 FROM mcm.consent k WHERE k.case_id = cp.case_id AND k.subject_person_id = cp.person_id
                              AND k.withdrawn_at IS NULL) AS "IsConsentSubject",
                   EXISTS (SELECT 1 FROM mcm.consent k WHERE k.case_id = cp.case_id AND k.signed_by_person_id = cp.person_id
                              AND k.withdrawn_at IS NULL)
                   AND NOT EXISTS (SELECT 1 FROM mcm.case_participant o WHERE o.case_id = cp.case_id AND o.person_id = cp.person_id
                                      AND o.id <> cp.id AND o.role <> 'subject') AS "IsOnlySignerRow"
              FROM mcm.case_participant cp WHERE cp.id = @participantId AND cp.case_id = @caseId
            """, new { participantId, caseId }, ct));
        if (row is null)
            return;
        if (row.Role == ParticipantRoles.Subject && newRole != ParticipantRoles.Subject && row.IsConsentSubject)
            throw new ChangeRefusedException("A consent form on the case is for this person. Record its withdrawal first, or keep them as a subject.");
        if (row.Role != ParticipantRoles.Subject && (newRole is null || newRole == ParticipantRoles.Subject) && row.IsOnlySignerRow)
            throw new ChangeRefusedException("This person signed a consent form on the case. Record its withdrawal first, or keep them on the case.");
    }

    private sealed class ConsentPeopleRow
    {
        public string Role { get; set; } = string.Empty;
        public bool IsConsentSubject { get; set; }
        public bool IsOnlySignerRow { get; set; }
    }

    public async Task<bool> CanChooseTipContactsAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var can = await CanChooseTipContactsAsync(s, caseId, ct);
        await s.CommitAsync(ct);
        return can;
    }

    private static Task<bool> CanChooseTipContactsAsync(DbSession s, Guid caseId, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT mcm.can_edit_case(@userId, @caseId)
               AND (mcm.user_has_role(@userId, 'director')
                    OR EXISTS (SELECT 1 FROM mcm.case_assignment a
                                WHERE a.case_id = @caseId AND a.user_id = @userId AND a.is_lead AND a.ended_at IS NULL))
            """, new { userId = s.UserId, caseId }, ct));

    /// <summary>
    /// Tip contacts (CASE-31): a law-enforcement contact is one by default; only the lead contact
    /// or a Director may add others or turn one off. A tip contact is law enforcement or a
    /// professional (someone with an organization connection, PRO-1).
    /// </summary>
    /// <param name="stored">The participant as saved, or null for a new participant.</param>
    private static async Task CheckTipContactAsync(DbSession s, CaseParticipantUpdate p, CurrentRow? stored, CancellationToken ct)
    {
        var usual = stored?.IsTipContact ?? p.Role == "law_enforcement";
        var canChoose = await CanChooseTipContactsAsync(s, p.CaseId, ct);
        if (p.IsTipContact != usual && !canChoose)
            throw new ChangeRefusedException("Only the case's lead contact or a Director can choose its tip contacts.");
        // Checked as someone becomes a tip contact; and, for those who could untick the box, as a
        // tip contact stops being law enforcement. Anyone else's unrelated edit isn't refused.
        var becomes = p.IsTipContact
            && (stored is null || !stored.IsTipContact || (canChoose && stored.Role == "law_enforcement"));
        if (becomes && p.Role != "law_enforcement" && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.is_professional(@PersonId)", new { p.PersonId }, ct)))
            throw new ChangeRefusedException("A tip contact is a law-enforcement contact or a professional: add their organization to their record first.");
    }

    private sealed class CurrentRow
    {
        public Guid PersonId { get; set; }
        public bool IsTipContact { get; set; }
        public string Role { get; set; } = string.Empty;
    }

    private static async Task EnsureCanEditAsync(DbSession s, Guid caseId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_case(@userId, @caseId)", new { userId = s.UserId, caseId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
        // Changes to one case's participants happen one at a time.
        await s.Connection.ExecuteAsync(s.Command("SELECT 1 FROM mcm.case_file WHERE id = @caseId FOR UPDATE", new { caseId }, ct));
    }

    /// <summary>
    /// One row per person and role; adult or minor is set by hand only when it can't be worked out
    /// from the birth date (CASE-18), as of the day they went missing or the case opened.
    /// </summary>
    private static async Task CheckRoleAndAgeAsync(DbSession s, CaseParticipantUpdate p, CancellationToken ct)
    {
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.case_participant
                                WHERE case_id = @CaseId AND person_id = @PersonId AND role = @Role AND id <> @Id)
                """, p, ct)))
            throw new ChangeRefusedException("They already have that role on this case.");
        if (p.AgeGroup is null)
            return;
        var age = await s.Connection.QuerySingleAsync<AgeRow>(s.Command("""
            SELECT p.birth_date AS "BirthDate", p.birth_year AS "BirthYear",
                   coalesce(c.missing_since, (c.opened_at AT TIME ZONE 'America/Chicago')::date) AS "OnDate"
              FROM mcm.person p, mcm.case_file c
             WHERE p.id = @PersonId AND c.id = @CaseId
            """, p, ct));
        var on = DateOnly.FromDateTime(age.OnDate);
        var known = age.BirthDate is not null
            || (age.BirthYear is { } year && on.Year - year != 18);
        if (known)
            throw new ChangeRefusedException("Adult or minor is worked out from the birth date, so it isn't set by hand (CASE-18).");
    }

    private sealed class AgeRow
    {
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public DateTime OnDate { get; set; }
    }

    private static void Check(CaseParticipantUpdate p)
    {
        if (!ParticipantRoles.All.Contains(p.Role))
            throw new ChangeRefusedException("Choose the person's role on the case.");
        if (p.FromOn is { } from && p.ToOn is { } to && to < from)
            throw new ChangeRefusedException("The end date can't be before the start date.");
        if (p.AgeGroup is not null)
        {
            if (p.Role != ParticipantRoles.Subject)
                throw new ChangeRefusedException("Adult or minor is set only for a subject (CASE-18).");
            if (p.AgeGroup is not (AgeGroups.Adult or AgeGroups.Minor))
                throw new ChangeRefusedException("Choose adult or minor.");
            if (string.IsNullOrWhiteSpace(p.AgeGroupReason))
                throw new ChangeRefusedException("Say why adult or minor is set by hand (CASE-18).");
        }
    }

    private static object Parameters(CaseParticipantUpdate p, Guid? userId) => new
    {
        p.Id,
        p.CaseId,
        p.PersonId,
        p.Role,
        p.FromOn,
        p.ToOn,
        Notes = Trim(p.Notes),
        p.IsTipContact,
        p.AgeGroup,
        AgeGroupReason = p.AgeGroup is null ? null : Trim(p.AgeGroupReason),
        p.Version,
        userId,
    };

    private static ExternalReferenceUpdate Check(ExternalReferenceUpdate r)
    {
        if (!ExternalReferenceKinds.All.Contains(r.Kind))
            throw new ChangeRefusedException("Choose the kind of reference.");
        var number = Trim(r.ReferenceNumber) ?? throw new ChangeRefusedException("Give the reference number.");
        if (number.Length > 100)
            throw new ChangeRefusedException("A reference number is at most 100 characters.");
        return r with { ReferenceNumber = number, Agency = Trim(r.Agency), Notes = Trim(r.Notes) };
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTimeOffset? Utc(DateTime? value)
        => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private sealed class IdVersionRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }

    private sealed class ParticipantRow
    {
        public Guid Id { get; set; }
        public Guid CaseId { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public string Role { get; set; } = string.Empty;
        public DateTime? FromOn { get; set; }
        public DateTime? ToOn { get; set; }
        public string? Notes { get; set; }
        public bool IsTipContact { get; set; }
        public string? AgeGroup { get; set; }
        public string? AgeGroupReason { get; set; }
        public string? AgeGroupSetBy { get; set; }
        public DateTime? AgeGroupSetAt { get; set; }
        public long Version { get; set; }
        public DateTime AgeOnDate { get; set; }
        public bool DoNotDisclose { get; set; }

        public CaseParticipantData ToData() => new(Id, CaseId, PersonId, PersonName, TaskDal.Date(BirthDate), BirthYear, Role,
            TaskDal.Date(FromOn), TaskDal.Date(ToOn), Notes, IsTipContact, AgeGroup, AgeGroupReason, AgeGroupSetBy,
            Utc(AgeGroupSetAt), Version, DateOnly.FromDateTime(AgeOnDate), DoNotDisclose);
    }

    private sealed class ReferenceRow
    {
        public Guid Id { get; set; }
        public Guid CaseId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string? Agency { get; set; }
        public string ReferenceNumber { get; set; } = string.Empty;
        public string? Notes { get; set; }
        public long Version { get; set; }

        public ExternalReferenceData ToData() => new(Id, CaseId, Kind, Agency, ReferenceNumber, Notes, Version);
    }

    private sealed class ProfileRow
    {
        public Guid? Id { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string? Height { get; set; }
        public string? Weight { get; set; }
        public string? Build { get; set; }
        public string? Hair { get; set; }
        public string? Eyes { get; set; }
        public string? DistinguishingFeatures { get; set; }
        public string? RiskNotes { get; set; }
        public DateTime? LastSeenAt { get; set; }
        public string? LastSeenLocation { get; set; }
        public string? Circumstances { get; set; }
        public bool CanEdit { get; set; }
        public bool FromEarlierCase { get; set; }
        public long Version { get; set; }
    }

    private sealed class PersonCaseRow
    {
        public Guid CaseId { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Roles { get; set; } = string.Empty;
        public bool Visible { get; set; }
        public string? LeadName { get; set; }
    }
}
