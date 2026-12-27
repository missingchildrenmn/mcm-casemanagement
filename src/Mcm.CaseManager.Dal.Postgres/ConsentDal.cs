using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class ConsentDal(DbSessionFactory sessions) : IConsentDal
{
    private const string NameSql = "concat_ws(' ', nullif({0}.given_name, ''), nullif({0}.family_name, ''))";

    private static string Name(string alias) => string.Format(System.Globalization.CultureInfo.InvariantCulture, NameSql, alias);

    private static readonly string SummarySql = $"""
        SELECT k.id AS "Id", {Name("sp")} AS "SubjectName", {Name("sb")} AS "SignedByName", k.authority AS "Authority",
               k.signed_on AS "SignedOn",
               coalesce((SELECT array_agg(cs.name ORDER BY cs.sort_order, cs.name)
                           FROM mcm.consent_covered_service x JOIN mcm.consent_service cs ON cs.id = x.service_id
                          WHERE x.consent_id = k.id), '{"{}"}') AS "Services",
               mcm.consent_is_current(k.id) AS "IsCurrent",
               mcm.subject_is_adult(k.case_id, k.subject_person_id) AS "SubjectIsAdult",
               (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'consent' AND l.team_record_id = k.id)::int AS "FileCount",
               CASE WHEN {CheckCountsSql} THEN k.verified_at END AS "VerifiedAt", k.withdrawn_at AS "WithdrawnAt",
               k.validation_method AS "ValidationMethod", k.media_restrictions AS "MediaRestrictions"
          FROM mcm.consent k
          JOIN mcm.person sp ON sp.id = k.subject_person_id
          JOIN mcm.person sb ON sb.id = k.signed_by_person_id
        """;

    /// <summary>The signing date, the way the signature was validated and the notary block are as they were when checked (CASE-32).</summary>
    private const string SameValidationSql = """
        (signed_on, validation_method, notarized_on, notary_state, notary_county, notary_name, notary_title, notary_commission_expires)
            IS NOT DISTINCT FROM (@SignedOn::date, @ValidationMethod::text, @NotarizedOn::date, @NotaryState::text, @NotaryCounty::text,
                                  @NotaryName::text, @NotaryTitle::text, @NotaryCommissionExpires::date)
        """;

    /// <summary>The check counts: one made while the person counted as a minor doesn't once they are an adult (CASE-20).</summary>
    private const string CheckCountsSql = "(k.verified_as_adult OR NOT mcm.subject_is_adult(k.case_id, k.subject_person_id))";

    public async Task<CaseConsentsData?> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var flags = await s.Connection.QuerySingleOrDefaultAsync<FlagsRow>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = @caseId AND cp.role = 'subject' AND mcm.subject_is_adult(@caseId, cp.person_id)
                              AND NOT EXISTS (SELECT 1 FROM mcm.consent k
                                               WHERE k.case_id = @caseId AND k.subject_person_id = cp.person_id
                                                 AND mcm.consent_is_current(k.id))) AS "AdultNeedsConsent",
                   coalesce((SELECT array_agg(cs.name ORDER BY cs.sort_order, cs.name) FROM mcm.consent_service cs
                              WHERE NOT cs.retired AND NOT mcm.case_has_consent(@caseId, cs.id)), '{}') AS "Uncovered"
             WHERE mcm.can_see_case(@userId, @caseId)
            """, new { caseId, userId = s.UserId }, ct));
        if (flags is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<SummaryRow>(s.Command(
            SummarySql + " WHERE k.case_id = @caseId ORDER BY k.withdrawn_at IS NOT NULL, NOT mcm.consent_is_current(k.id), k.signed_on DESC, k.id DESC",
            new { caseId }, ct));
        await s.CommitAsync(ct);
        var list = rows.Select(r => r.ToData()).ToList();
        return new CaseConsentsData(list, list.Any(c => c.IsCurrent), flags.AdultNeedsConsent, flags.Uncovered);
    }

    public async Task<ConsentData?> GetAsync(Guid consentId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<DetailRow>(s.Command($"""
            SELECT k.id AS "Id", k.case_id AS "CaseId", c.number AS "CaseNumber",
                   k.subject_person_id AS "SubjectPersonId", {Name("sp")} AS "SubjectName",
                   k.signed_by_person_id AS "SignedByPersonId", {Name("sb")} AS "SignedByName",
                   k.authority AS "Authority", k.authority_note AS "AuthorityNote", k.signed_on AS "SignedOn", k.notes AS "Notes",
                   coalesce((SELECT array_agg(x.service_id) FROM mcm.consent_covered_service x WHERE x.consent_id = k.id), '{"{}"}') AS "ServiceIds",
                   r.display_name AS "RecordedBy", k.created_at AS "RecordedAt",
                   CASE WHEN {CheckCountsSql} THEN v.display_name END AS "VerifiedBy",
                   CASE WHEN {CheckCountsSql} THEN k.verified_at END AS "VerifiedAt",
                   k.withdrawn_at AS "WithdrawnAt", w.display_name AS "WithdrawnBy", k.withdrawal_note AS "WithdrawalNote",
                   mcm.consent_is_current(k.id) AS "IsCurrent",
                   mcm.subject_is_adult(k.case_id, k.subject_person_id) AS "SubjectIsAdult",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'consent' AND l.team_record_id = k.id)::int AS "FileCount",
                   k.withdrawn_at IS NULL AND mcm.can_edit_case(@userId, k.case_id) AS "CanEdit",
                   k.xmin::text::bigint AS "Version",
                   k.validation_method AS "ValidationMethod", k.notarized_on AS "NotarizedOn", k.notary_state AS "NotaryState",
                   k.notary_county AS "NotaryCounty", k.notary_name AS "NotaryName", k.notary_title AS "NotaryTitle",
                   k.notary_commission_expires AS "NotaryCommissionExpires", k.media_restrictions AS "MediaRestrictions"
              FROM mcm.consent k
              JOIN mcm.case_file c ON c.id = k.case_id
              JOIN mcm.person sp ON sp.id = k.subject_person_id
              JOIN mcm.person sb ON sb.id = k.signed_by_person_id
              LEFT JOIN mcm.app_user r ON r.id = k.recorded_by
              LEFT JOIN mcm.app_user v ON v.id = k.verified_by
              LEFT JOIN mcm.app_user w ON w.id = k.withdrawn_by
             WHERE k.id = @consentId AND mcm.can_see_case(@userId, k.case_id)
            """, new { consentId, userId = s.UserId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var choices = await ChoicesAsync(s, row.CaseId, row.CaseNumber, ct);
        // A withdrawn form's people may have left the case since: it still shows who they were.
        if (!choices.Subjects.Any(p => p.PersonId == row.SubjectPersonId))
            choices = choices with { Subjects = [.. choices.Subjects, new ConsentPersonChoice(row.SubjectPersonId, row.SubjectName, null, row.SubjectIsAdult)] };
        if (!choices.Signers.Any(p => p.PersonId == row.SignedByPersonId))
            choices = choices with { Signers = [.. choices.Signers, new ConsentPersonChoice(row.SignedByPersonId, row.SignedByName, null, false)] };
        await s.CommitAsync(ct);
        return new ConsentData(row.Id, row.CaseId, row.CaseNumber, row.SubjectPersonId, row.SubjectName, row.SignedByPersonId,
            row.SignedByName, row.Authority, row.AuthorityNote, DateOnly.FromDateTime(row.SignedOn), row.Notes, row.ServiceIds,
            row.RecordedBy, InquiryDal.Utc(row.RecordedAt).UtcDateTime, row.VerifiedBy, Utc(row.VerifiedAt), Utc(row.WithdrawnAt),
            row.WithdrawnBy, row.WithdrawalNote, row.IsCurrent, row.SubjectIsAdult, row.FileCount, row.CanEdit, row.Version, choices,
            row.ValidationMethod,
            row.NotarizedOn is { } notarized
                ? new ConsentNotary(DateOnly.FromDateTime(notarized), row.NotaryState ?? string.Empty, row.NotaryCounty, row.NotaryName,
                    row.NotaryTitle, row.NotaryCommissionExpires is { } expires ? DateOnly.FromDateTime(expires) : null)
                : null,
            row.MediaRestrictions);
    }

    public async Task<ConsentChoicesData?> GetChoicesAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var number = await s.Connection.QuerySingleOrDefaultAsync<string>(s.Command(
            "SELECT number FROM mcm.case_file WHERE id = @caseId AND mcm.can_edit_case(@userId, id)", new { caseId, userId = s.UserId }, ct));
        var choices = number is null ? null : await ChoicesAsync(s, caseId, number, ct);
        await s.CommitAsync(ct);
        return choices;
    }

    public async Task<(Guid Id, long Version)> AddAsync(ConsentUpdate consent, CancellationToken ct = default)
    {
        var clean = Check(consent);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, clean.CaseId, ct);
        await CheckPeopleAsync(s, clean, ct);
        var row = await s.Connection.QuerySingleAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.consent (case_id, subject_person_id, signed_by_person_id, authority, authority_note, signed_on, notes, recorded_by,
                                     validation_method, notarized_on, notary_state, notary_county, notary_name, notary_title,
                                     notary_commission_expires, media_restrictions)
            VALUES (@CaseId, @SubjectPersonId, @SignedByPersonId, @Authority, @AuthorityNote, @SignedOn::date, @Notes, @userId,
                    @ValidationMethod, @NotarizedOn::date, @NotaryState, @NotaryCounty, @NotaryName, @NotaryTitle,
                    @NotaryCommissionExpires::date, @MediaRestrictions)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(clean, s.UserId), ct));
        await SetServicesAsync(s, row.Id, clean.ServiceIds, ct);
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(ConsentUpdate consent, CancellationToken ct = default)
    {
        var clean = Check(consent);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, clean.CaseId, ct);
        await EnsureNotWithdrawnAsync(s, clean.CaseId, clean.Id, ct);
        await CheckPeopleAsync(s, clean, ct);
        var before = await ConsentChecks.CoveredServicesAsync(s, clean.CaseId, ct);
        // Who it is for, who signed it and when, under what authority, and how the signature was
        // validated are what the check looked at.
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command($"""
            UPDATE mcm.consent
               SET verified_by = CASE WHEN subject_person_id = @SubjectPersonId AND signed_by_person_id = @SignedByPersonId
                                           AND authority = @Authority AND authority_note IS NOT DISTINCT FROM @AuthorityNote
                                           AND {SameValidationSql}
                                      THEN verified_by END,
                   verified_at = CASE WHEN subject_person_id = @SubjectPersonId AND signed_by_person_id = @SignedByPersonId
                                           AND authority = @Authority AND authority_note IS NOT DISTINCT FROM @AuthorityNote
                                           AND {SameValidationSql}
                                      THEN verified_at END,
                   verified_as_adult = CASE WHEN subject_person_id = @SubjectPersonId AND signed_by_person_id = @SignedByPersonId
                                                 AND authority = @Authority AND authority_note IS NOT DISTINCT FROM @AuthorityNote
                                                 AND {SameValidationSql}
                                            THEN verified_as_adult ELSE false END,
                   subject_person_id = @SubjectPersonId, signed_by_person_id = @SignedByPersonId, authority = @Authority,
                   authority_note = @AuthorityNote, signed_on = @SignedOn::date, notes = @Notes,
                   validation_method = @ValidationMethod, notarized_on = @NotarizedOn::date, notary_state = @NotaryState,
                   notary_county = @NotaryCounty, notary_name = @NotaryName, notary_title = @NotaryTitle,
                   notary_commission_expires = @NotaryCommissionExpires::date, media_restrictions = @MediaRestrictions
             WHERE id = @Id AND case_id = @CaseId AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Args(clean, s.UserId), ct));
        if (version is null)
            throw new ConcurrencyException("Someone else saved this consent form after you opened it. Reload to see their changes, then make yours again.");
        await SetServicesAsync(s, clean.Id, clean.ServiceIds, ct);
        // A service unticked, or the check cleared, takes down what it covered (CASE-30).
        await ConsentChecks.TakeDownLostAsync(s, clean.CaseId, before, "The consent form was changed and no longer covers this (CASE-30).", ct);
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task VerifyAsync(Guid caseId, Guid consentId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, caseId, ct);
        await EnsureNotWithdrawnAsync(s, caseId, consentId, ct);
        var state = await s.Connection.QuerySingleAsync<VerifyRow>(s.Command("""
            SELECT mcm.subject_is_adult(k.case_id, k.subject_person_id) AS "IsAdult", k.authority AS "Authority",
                   k.validation_method IS NOT NULL AS "HasValidation",
                   EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.team_kind = 'consent' AND l.team_record_id = k.id) AS "HasFiles",
                   k.verified_at IS NOT NULL
                   AND (k.verified_as_adult OR NOT mcm.subject_is_adult(k.case_id, k.subject_person_id)) AS "Verified",
                   EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = k.case_id AND cp.person_id = k.subject_person_id AND cp.role = 'subject') AS "IsSubject"
              FROM mcm.consent k WHERE k.id = @consentId
            """, new { consentId }, ct));
        // Before "already checked": a check from before signatures were validated doesn't count.
        if (!state.HasValidation)
            throw new ChangeRefusedException("Record how the signature was validated first: by a notary, or a selfie with the signer's government ID (CASE-32).");
        if (state.Verified)
            throw new ChangeRefusedException("This form has already been checked.");
        if (!state.IsSubject)
            throw new ChangeRefusedException("The person this form is for is no longer a subject of the case.");
        if (state.IsAdult && !ConsentAuthorities.IsLegal(state.Authority))
            throw new ChangeRefusedException("For an adult, the form must be signed by someone with legal authority for them (CASE-20).");
        if (state.IsAdult && !state.HasFiles)
            throw new ChangeRefusedException("Attach the documents that show the signer's legal authority first (CASE-20).");
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.consent SET verified_by = @userId, verified_at = now(), verified_as_adult = @adult WHERE id = @consentId",
            new { consentId, userId = s.UserId, adult = state.IsAdult }, ct));
        await s.CommitAsync(ct);
    }

    public async Task WithdrawAsync(Guid caseId, Guid consentId, string note, CancellationToken ct = default)
    {
        var why = string.IsNullOrWhiteSpace(note) ? throw new ChangeRefusedException("Say how and when the consent was withdrawn.") : note.Trim();
        await using var s = await sessions.BeginAsync(ct);
        await EnsureCanEditAsync(s, caseId, ct);
        await EnsureNotWithdrawnAsync(s, caseId, consentId, ct);
        var before = await ConsentChecks.CoveredServicesAsync(s, caseId, ct);
        // Work done under this form may outlast its counting (for example, it was recorded before
        // signatures had to be validated): what is still running under it is taken down too.
        before.UnionWith(await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT x.service_id FROM mcm.consent_covered_service x
             WHERE x.consent_id = @consentId
               AND (EXISTS (SELECT 1 FROM mcm.publicity p JOIN mcm.publicity_type pt ON pt.id = p.type_id
                             WHERE p.case_id = @caseId AND p.ended_on IS NULL AND pt.consent_service_id = x.service_id)
                    OR EXISTS (SELECT 1 FROM mcm.activity a JOIN mcm.activity_type at ON at.id = a.type_id
                                WHERE a.case_id = @caseId AND at.consent_service_id = x.service_id))
            """, new { consentId, caseId }, ct)));
        await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.consent SET withdrawn_at = now(), withdrawn_by = @userId, withdrawal_note = @why WHERE id = @consentId
            """, new { consentId, why, userId = s.UserId }, ct));
        // What it covered that no other current form does is taken down and stopped (CASE-30).
        await ConsentChecks.TakeDownLostAsync(s, caseId, before, "The consent form was withdrawn (CASE-30).", ct);
        await s.CommitAsync(ct);
    }

    // --- Helpers ---

    private static async Task<ConsentChoicesData> ChoicesAsync(DbSession s, Guid caseId, string caseNumber, CancellationToken ct)
    {
        var people = await s.Connection.QueryAsync<PersonRow>(s.Command($"""
            SELECT DISTINCT ON (cp.person_id, cp.role = 'subject')
                   cp.person_id AS "PersonId", {Name("p")} AS "Name", cp.role AS "Role",
                   cp.role = 'subject' AS "IsSubject",
                   cp.role = 'subject' AND mcm.subject_is_adult(@caseId, cp.person_id) AS "IsAdult"
              FROM mcm.case_participant cp
              JOIN mcm.person p ON p.id = cp.person_id
             WHERE cp.case_id = @caseId
             ORDER BY cp.person_id, cp.role = 'subject', cp.role
            """, new { caseId }, ct));
        var services = await s.Connection.QueryAsync<ConsentServiceChoice>(s.Command("""
            SELECT id AS "Id", name AS "Name", retired AS "Retired" FROM mcm.consent_service ORDER BY retired, sort_order, name
            """, null, ct));
        var ordered = people.OrderBy(p => p.Name, StringComparer.CurrentCulture).ToList();
        return new ConsentChoicesData(caseNumber,
            [.. ordered.Where(p => p.IsSubject).Select(p => new ConsentPersonChoice(p.PersonId, p.Name, p.Role, p.IsAdult))],
            [.. ordered.Where(p => !p.IsSubject).Select(p => new ConsentPersonChoice(p.PersonId, p.Name, p.Role, false))],
            [.. services]);
    }

    private static ConsentUpdate Check(ConsentUpdate consent)
    {
        ArgumentNullException.ThrowIfNull(consent);
        if (!ConsentAuthorities.All.Contains(consent.Authority))
            throw new ChangeRefusedException("Choose the signer's relationship or authority.");
        var note = Trim(consent.AuthorityNote);
        if (consent.Authority == ConsentAuthorities.Other && note is null)
            throw new ChangeRefusedException("Say what the signer's authority is.");
        if (consent.SignedOn > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)))
            throw new ChangeRefusedException("The date signed can't be in the future.");
        if (consent.ServiceIds.Count == 0)
            throw new ChangeRefusedException("Choose the services the form covers (CASE-27).");
        if (consent.SubjectPersonId == consent.SignedByPersonId)
            throw new ChangeRefusedException("The form is signed by someone with authority for the person, not by the person themselves.");
        return consent with
        {
            AuthorityNote = note,
            Notes = Trim(consent.Notes),
            ServiceIds = [.. consent.ServiceIds.Distinct()],
            ValidationMethod = Trim(consent.ValidationMethod),
            Notary = CheckNotary(consent),
            MediaRestrictions = Trim(consent.MediaRestrictions),
        };
    }

    /// <summary>The notary block, for a notarized form only (CASE-32).</summary>
    private static ConsentNotary? CheckNotary(ConsentUpdate consent)
    {
        var method = Trim(consent.ValidationMethod);
        if (method is not null && !ConsentValidations.All.Contains(method))
            throw new ChangeRefusedException("Choose how the signature was validated.");
        if (method != ConsentValidations.Notary)
            return null;
        if (consent.Notary is not { } notary || Trim(notary.State) is not { } state)
            throw new ChangeRefusedException("Give the date and state from the notary's block (CASE-32).");
        if (notary.NotarizedOn > McmTime.LocalDate(DateTimeOffset.UtcNow))
            throw new ChangeRefusedException("The date notarized can't be in the future.");
        if (notary.NotarizedOn < consent.SignedOn)
            throw new ChangeRefusedException("The date notarized can't be before the date signed.");
        if (notary.CommissionExpires < notary.NotarizedOn)
            throw new ChangeRefusedException("The notary's commission had expired when the form was notarized, so it doesn't validate the signature.");
        return notary with { State = state, County = Trim(notary.County), Name = Trim(notary.Name), Title = Trim(notary.Title) };
    }

    /// <summary>The form is for a subject of the case and signed by someone else on the case; an adult needs a legal authority (CASE-20).</summary>
    private static async Task CheckPeopleAsync(DbSession s, ConsentUpdate c, CancellationToken ct)
    {
        // Held until the form is saved, so removing either person waits for it (and then sees it).
        await s.Connection.ExecuteAsync(s.Command("""
            SELECT 1 FROM mcm.case_participant
             WHERE case_id = @CaseId AND person_id IN (@SubjectPersonId, @SignedByPersonId) FOR SHARE
            """, c, ct));
        var check = await s.Connection.QuerySingleAsync<PeopleRow>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.case_participant WHERE case_id = @CaseId AND person_id = @SubjectPersonId AND role = 'subject') AS "IsSubject",
                   EXISTS (SELECT 1 FROM mcm.case_participant WHERE case_id = @CaseId AND person_id = @SignedByPersonId AND role <> 'subject') AS "SignerOnCase",
                   mcm.subject_is_adult(@CaseId, @SubjectPersonId) AS "IsAdult"
            """, c, ct));
        if (!check.IsSubject)
            throw new ChangeRefusedException("Choose one of the case's subjects.");
        if (!check.SignerOnCase)
            throw new ChangeRefusedException("Add the signer to the case's people first, then choose them.");
        if (check.IsAdult && !ConsentAuthorities.IsLegal(c.Authority))
            throw new ChangeRefusedException("For an adult, the form must be signed by someone with legal authority for them: conservatorship, power of attorney, guardianship, a court order or other (CASE-20).");
    }

    /// <summary>Makes the covered services the ones given; true when anything changed. A retired service can be kept, not added.</summary>
    private static async Task<bool> SetServicesAsync(DbSession s, Guid consentId, IReadOnlyList<Guid> serviceIds, CancellationToken ct)
    {
        var ids = serviceIds.ToArray();
        if (await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM unnest(@ids) i
                                WHERE NOT EXISTS (SELECT 1 FROM mcm.consent_service cs WHERE cs.id = i AND NOT cs.retired)
                                  AND NOT EXISTS (SELECT 1 FROM mcm.consent_covered_service x WHERE x.consent_id = @consentId AND x.service_id = i))
                """, new { ids, consentId }, ct)))
            throw new ChangeRefusedException("Choose the services from the list.");
        var removed = await s.Connection.ExecuteAsync(s.Command(
            "DELETE FROM mcm.consent_covered_service WHERE consent_id = @consentId AND NOT (service_id = ANY(@ids))", new { ids, consentId }, ct));
        var added = await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.consent_covered_service (consent_id, service_id)
            SELECT @consentId, i FROM unnest(@ids) i
            ON CONFLICT (consent_id, service_id) DO NOTHING
            """, new { ids, consentId }, ct));
        return removed + added > 0;
    }

    private static async Task EnsureCanEditAsync(DbSession s, Guid caseId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_edit_case(@userId, @caseId)", new { userId = s.UserId, caseId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
    }

    private static async Task EnsureNotWithdrawnAsync(DbSession s, Guid caseId, Guid consentId, CancellationToken ct)
    {
        var withdrawn = await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command(
            "SELECT withdrawn_at IS NOT NULL FROM mcm.consent WHERE id = @consentId AND case_id = @caseId FOR UPDATE",
            new { consentId, caseId }, ct))
            ?? throw new RecordNotFoundException("That consent form isn't on this case.");
        if (withdrawn)
            throw new ChangeRefusedException("This consent form has been withdrawn, so it no longer changes.");
    }

    private static DynamicParameters Args(ConsentUpdate c, Guid? userId)
    {
        var args = new DynamicParameters(new
        {
            c.Id,
            c.CaseId,
            c.SubjectPersonId,
            c.SignedByPersonId,
            c.Authority,
            c.AuthorityNote,
            SignedOn = c.SignedOn.ToDateTime(TimeOnly.MinValue),
            c.Notes,
            c.Version,
            c.ValidationMethod,
            NotarizedOn = c.Notary?.NotarizedOn.ToDateTime(TimeOnly.MinValue),
            NotaryState = c.Notary?.State,
            NotaryCounty = c.Notary?.County,
            NotaryName = c.Notary?.Name,
            NotaryTitle = c.Notary?.Title,
            NotaryCommissionExpires = c.Notary?.CommissionExpires?.ToDateTime(TimeOnly.MinValue),
            c.MediaRestrictions,
        });
        args.Add("userId", userId);
        return args;
    }

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private sealed class FlagsRow
    {
        public bool AdultNeedsConsent { get; set; }
        public string[] Uncovered { get; set; } = [];
    }

    private sealed class SummaryRow
    {
        public Guid Id { get; set; }
        public string SubjectName { get; set; } = string.Empty;
        public string SignedByName { get; set; } = string.Empty;
        public string Authority { get; set; } = string.Empty;
        public DateTime SignedOn { get; set; }
        public string[] Services { get; set; } = [];
        public bool IsCurrent { get; set; }
        public bool SubjectIsAdult { get; set; }
        public int FileCount { get; set; }
        public DateTime? VerifiedAt { get; set; }
        public DateTime? WithdrawnAt { get; set; }
        public string? ValidationMethod { get; set; }
        public string? MediaRestrictions { get; set; }

        public ConsentSummaryData ToData() => new(Id, SubjectName, SignedByName, Authority, DateOnly.FromDateTime(SignedOn), Services,
            IsCurrent, SubjectIsAdult, FileCount, Utc(VerifiedAt), Utc(WithdrawnAt), ValidationMethod, MediaRestrictions);
    }

    private sealed class DetailRow
    {
        public Guid Id { get; set; }
        public Guid CaseId { get; set; }
        public string CaseNumber { get; set; } = string.Empty;
        public Guid SubjectPersonId { get; set; }
        public string SubjectName { get; set; } = string.Empty;
        public Guid SignedByPersonId { get; set; }
        public string SignedByName { get; set; } = string.Empty;
        public string Authority { get; set; } = string.Empty;
        public string? AuthorityNote { get; set; }
        public DateTime SignedOn { get; set; }
        public string? Notes { get; set; }
        public Guid[] ServiceIds { get; set; } = [];
        public string? RecordedBy { get; set; }
        public DateTime RecordedAt { get; set; }
        public string? VerifiedBy { get; set; }
        public DateTime? VerifiedAt { get; set; }
        public DateTime? WithdrawnAt { get; set; }
        public string? WithdrawnBy { get; set; }
        public string? WithdrawalNote { get; set; }
        public bool IsCurrent { get; set; }
        public bool SubjectIsAdult { get; set; }
        public int FileCount { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }
        public string? ValidationMethod { get; set; }
        public DateTime? NotarizedOn { get; set; }
        public string? NotaryState { get; set; }
        public string? NotaryCounty { get; set; }
        public string? NotaryName { get; set; }
        public string? NotaryTitle { get; set; }
        public DateTime? NotaryCommissionExpires { get; set; }
        public string? MediaRestrictions { get; set; }
    }

    private sealed class PersonRow
    {
        public Guid PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Role { get; set; }
        public bool IsSubject { get; set; }
        public bool IsAdult { get; set; }
    }

    private sealed class PeopleRow
    {
        public bool IsSubject { get; set; }
        public bool SignerOnCase { get; set; }
        public bool IsAdult { get; set; }
    }

    private sealed class VerifyRow
    {
        public bool IsAdult { get; set; }
        public string Authority { get; set; } = string.Empty;
        public bool HasFiles { get; set; }
        public bool HasValidation { get; set; }
        public bool Verified { get; set; }
        public bool IsSubject { get; set; }
    }

    private sealed class IdVersionRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }
}
