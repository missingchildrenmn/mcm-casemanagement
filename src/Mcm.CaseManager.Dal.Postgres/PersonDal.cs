using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Every query filters with <c>mcm.can_see_person</c> or <c>mcm.can_edit_person</c> for the
/// session's user, so a person the user may not see is never read or changed.
/// </summary>
public sealed class PersonDal(DbSessionFactory sessions) : IPersonDal
{
    /// <summary>Lowest score a search result needs (0 to 1).</summary>
    public const double SearchThreshold = 0.3;

    /// <summary>Lowest name similarity for a duplicate warning (0 to 1).</summary>
    public const double DuplicateNameThreshold = 0.45;

    public async Task<PersonData?> GetAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        var row = await s.Connection.QuerySingleOrDefaultAsync<PersonRow>(s.Command("""
            SELECT id AS "Id", given_name AS "GivenName", family_name AS "FamilyName",
                   birth_date AS "BirthDate", birth_year AS "BirthYear", gender AS "Gender",
                   interpreter_needed AS "InterpreterNeeded", notes AS "Notes",
                   do_not_disclose AS "DoNotDisclose", do_not_disclose_reason AS "DoNotDiscloseReason",
                   xmin::text::bigint AS "Version",
                   mcm.can_see_client_data(@userId, id) AS "ClientDataVisible",
                   mcm.can_edit_person(@userId, id) AS "CanEdit"
              FROM mcm.person
             WHERE id = @personId AND merged_into IS NULL AND mcm.can_see_person(@userId, id)
            """, args, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }

        var aliases = await s.Connection.QueryAsync<PersonAliasData>(s.Command("""
            SELECT id AS "Id", name AS "Name", kind AS "Kind"
              FROM mcm.person_alias WHERE person_id = @personId ORDER BY created_at, id
            """, args, ct));
        var languages = await s.Connection.QueryAsync<PersonLanguageData>(s.Command("""
            SELECT pl.id AS "Id", pl.language_id AS "LanguageId", l.name AS "LanguageName",
                   pl.is_primary AS "IsPrimary", pl.can_interpret AS "CanInterpret", pl.notes AS "Notes"
              FROM mcm.person_language pl
              JOIN mcm.language l ON l.id = pl.language_id
             WHERE pl.person_id = @personId
             ORDER BY pl.is_primary DESC, l.name
            """, args, ct));
        var contacts = await s.Connection.QueryAsync<ContactMethodData>(s.Command("""
            SELECT id AS "Id", kind AS "Kind", value AS "Value", safety AS "Safety",
                   instructions AS "Instructions", is_preferred AS "IsPreferred", is_current AS "IsCurrent",
                   person_organization_id AS "PersonOrganizationId"
              FROM mcm.contact_method
             WHERE person_id = @personId
             ORDER BY is_current DESC, is_preferred DESC, created_at, id
            """, args, ct));
        await s.CommitAsync(ct);

        // For a team member, others see only directory details (TEAM-9): no date of birth,
        // gender, notes or other names, and only the contacts the directory shows (current phones
        // and emails not marked unsafe, without instructions), so nothing from a time as a client.
        if (!row.ClientDataVisible)
            return new PersonData(row.Id, row.GivenName, row.FamilyName, null, null, null, false, null,
                row.Version, [],
                [.. languages.Select(l => l with { Notes = null })],
                [.. contacts.Where(DirectoryContact).Select(c => c with { Instructions = null })],
                ClientDataVisible: false, CanEdit: row.CanEdit, DoNotDisclose: row.DoNotDisclose);
        return new PersonData(row.Id, row.GivenName, row.FamilyName, AsDate(row.BirthDate), row.BirthYear,
            row.Gender, row.InterpreterNeeded, row.Notes, row.Version,
            [.. aliases], [.. languages], [.. contacts], CanEdit: row.CanEdit,
            DoNotDisclose: row.DoNotDisclose, DoNotDiscloseReason: row.DoNotDiscloseReason);
    }

    /// <summary>The contacts the team directory shows; the same rule as <c>TeamDal.ListDirectoryAsync</c>.</summary>
    internal static bool DirectoryContact(ContactMethodData c)
        => c.IsCurrent && c.Safety != "unsafe" && c.Kind is "phone" or "email";

    public async Task<(Guid Id, long Version)> InsertAsync(PersonData person, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        await using var s = await sessions.BeginAsync(ct);
        // can_see_person needs a person id; the role check it makes doesn't depend on which.
        var result = await s.Connection.QuerySingleOrDefaultAsync<InsertedRow>(s.Command("""
            INSERT INTO mcm.person (given_name, family_name, birth_date, birth_year, gender,
                                    interpreter_needed, notes, do_not_disclose, do_not_disclose_reason)
            SELECT @GivenName, @FamilyName, @BirthDate::date, @BirthYear, @Gender, @InterpreterNeeded, @Notes,
                   @DoNotDisclose, @DoNotDiscloseReason
             WHERE mcm.can_edit_person(@userId, '00000000-0000-0000-0000-000000000000'::uuid)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, PersonArgs(person, s.UserId), ct))
            ?? throw new RecordNotFoundException("You can't add people.");
        await s.CommitAsync(ct);
        return (result.Id, result.Version);
    }

    private sealed class InsertedRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }

    public async Task<long> UpdateAsync(PersonData person, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        await using var s = await sessions.BeginAsync(ct);
        // A birth date decides who is an adult (CASE-18), and so which consent forms count.
        var before = await ConsentChecks.CoveredForSubjectAsync(s, person.Id, ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.person
               SET given_name = @GivenName, family_name = @FamilyName, birth_date = @BirthDate::date,
                   birth_year = @BirthYear, gender = @Gender, interpreter_needed = @InterpreterNeeded,
                   notes = @Notes, do_not_disclose = @DoNotDisclose, do_not_disclose_reason = @DoNotDiscloseReason
             WHERE id = @Id AND xmin::text::bigint = @Version AND merged_into IS NULL
               AND mcm.can_edit_person(@userId, id)
            RETURNING xmin::text::bigint
            """, PersonArgs(person, s.UserId), ct));
        if (version is null)
        {
            var exists = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @Id AND merged_into IS NULL AND mcm.can_edit_person(@userId, id))",
                new { person.Id, userId = s.UserId }, ct));
            throw exists
                ? new ConcurrencyException("Someone else saved this person after you opened it. Reload to see their changes, then make yours again.")
                : new RecordNotFoundException("This person doesn't exist, or you can't change them.");
        }
        foreach (var (caseId, covered) in before)
            await ConsentChecks.TakeDownLostAsync(s, caseId, covered, "A consent form no longer counts after the person's birth date changed (CASE-30).", ct);
        await s.CommitAsync(ct);
        return version.Value;
    }

    public Task<Guid> InsertAliasAsync(Guid personId, PersonAliasData alias, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        return InsertChildAsync("""
            INSERT INTO mcm.person_alias (person_id, name, kind)
            SELECT @personId, @Name, @Kind WHERE mcm.can_edit_person(@userId, @personId)
            RETURNING id
            """, personId, new { alias.Name, alias.Kind }, ct);
    }

    public Task UpdateAliasAsync(Guid personId, PersonAliasData alias, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(alias);
        return ChangeChildAsync("""
            UPDATE mcm.person_alias SET name = @Name, kind = @Kind
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { alias.Id, alias.Name, alias.Kind }, ct);
    }

    public Task DeleteAliasAsync(Guid personId, Guid aliasId, CancellationToken ct = default)
        => ChangeChildAsync("""
            DELETE FROM mcm.person_alias
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { Id = aliasId }, ct);

    public Task<Guid> InsertLanguageAsync(Guid personId, PersonLanguageData language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(language);
        return InsertChildAsync("""
            INSERT INTO mcm.person_language (person_id, language_id, is_primary, can_interpret, notes)
            SELECT @personId, @LanguageId, @IsPrimary, @CanInterpret, @Notes
             WHERE mcm.can_edit_person(@userId, @personId)
            RETURNING id
            """, personId, new { language.LanguageId, language.IsPrimary, language.CanInterpret, language.Notes }, ct);
    }

    public Task UpdateLanguageAsync(Guid personId, PersonLanguageData language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(language);
        return ChangeChildAsync("""
            UPDATE mcm.person_language
               SET language_id = @LanguageId, is_primary = @IsPrimary, can_interpret = @CanInterpret, notes = @Notes
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { language.Id, language.LanguageId, language.IsPrimary, language.CanInterpret, language.Notes }, ct);
    }

    public Task DeleteLanguageAsync(Guid personId, Guid personLanguageId, CancellationToken ct = default)
        => ChangeChildAsync("""
            DELETE FROM mcm.person_language
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { Id = personLanguageId }, ct);

    public async Task<Guid> InsertContactMethodAsync(Guid personId, ContactMethodData contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        await using var s = await sessions.BeginAsync(ct);
        await LockConnectionAsync(s, personId, contact.PersonOrganizationId, ct);
        var id = await InsertChildAsync("""
            INSERT INTO mcm.contact_method (person_id, kind, value, safety, instructions, is_preferred, is_current, person_organization_id)
            SELECT @personId, @Kind, @Value, @Safety, @Instructions, @IsPreferred, @IsCurrent, @PersonOrganizationId
             WHERE mcm.can_edit_person(@userId, @personId)
            RETURNING id
            """, personId, new { contact.Kind, contact.Value, contact.Safety, contact.Instructions, contact.IsPreferred, contact.IsCurrent, contact.PersonOrganizationId }, ct);
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UpdateContactMethodAsync(Guid personId, ContactMethodData contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        await using var s = await sessions.BeginAsync(ct);
        await LockConnectionAsync(s, personId, contact.PersonOrganizationId, ct);
        await ChangeChildAsync("""
            UPDATE mcm.contact_method
               SET kind = @Kind, value = @Value, safety = @Safety, instructions = @Instructions,
                   is_preferred = @IsPreferred, is_current = @IsCurrent, person_organization_id = @PersonOrganizationId
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { contact.Id, contact.Kind, contact.Value, contact.Safety, contact.Instructions, contact.IsPreferred, contact.IsCurrent, contact.PersonOrganizationId }, ct);
        await s.CommitAsync(ct);
    }

    /// <summary>
    /// A work contact's organization connection (PRO-5) is still one of the person's, and stays
    /// so until the save commits.
    /// </summary>
    private static async Task LockConnectionAsync(DbSession s, Guid personId, Guid? connectionId, CancellationToken ct)
    {
        if (connectionId is not { } id)
            return;
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person_organization WHERE id = @id AND person_id = @personId FOR SHARE)
                """, new { id, personId }, ct)))
            throw new ConcurrencyException("The organization connection a work contact was tied to has been removed. Reload and try again.");
    }

    public Task DeleteContactMethodAsync(Guid personId, Guid contactMethodId, CancellationToken ct = default)
        => ChangeChildAsync("""
            DELETE FROM mcm.contact_method
             WHERE id = @Id AND person_id = @personId AND mcm.can_edit_person(@userId, @personId)
            """, personId, new { Id = contactMethodId }, ct);

    public async Task<IReadOnlyList<PersonSearchData>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var s = await sessions.BeginAsync(ct);
        // Each way of matching gives a score from 0 to 1; a person's best match wins.
        //  - names: similar (misspellings, word order) or partial (start of a word);
        //  - other names (aliases, nicknames, former names): the same;
        //  - phone: the digits typed appear in the number, whatever the formatting (a whole
        //    number scores 1, part of one less, by how much of it was typed);
        //  - email: the text typed appears in the address (scored the same way).
        // On a tie the person's own name is shown as the match, then other names.
        var rows = await s.Connection.QueryAsync<SearchRow>(s.Command("""
            WITH q AS (
                SELECT mcm.search_text(@query) AS t, mcm.phone_digits(@query) AS d
            ),
            hits AS (
                SELECT p.id, 'name' AS matched_on, NULL::text AS matched_text,
                       greatest(mcm.name_similarity(q.t, p.given_name || ' ' || p.family_name),
                                public.word_similarity(q.t, mcm.search_text(p.given_name || ' ' || p.family_name)),
                                CASE WHEN length(q.t) >= 2
                                      AND (' ' || mcm.search_text(p.given_name || ' ' || p.family_name)) LIKE '% ' || replace(replace(replace(q.t, '\', '\\'), '%', '\%'), '_', '\_') || '%'
                                     THEN 0.9 END) AS score
                  FROM mcm.person p, q
                 WHERE q.t <> ''
                UNION ALL
                SELECT a.person_id, 'other name', a.name,
                       greatest(mcm.name_similarity(q.t, a.name),
                                public.word_similarity(q.t, mcm.search_text(a.name)),
                                CASE WHEN length(q.t) >= 2
                                      AND (' ' || mcm.search_text(a.name)) LIKE '% ' || replace(replace(replace(q.t, '\', '\\'), '%', '\%'), '_', '\_') || '%'
                                     THEN 0.9 END)
                  FROM mcm.person_alias a, q
                 WHERE q.t <> '' AND mcm.can_see_client_data(@userId, a.person_id)
                UNION ALL
                SELECT c.person_id, 'phone', c.value,
                       CASE WHEN c.match_value = q.d THEN 1.0
                            ELSE 0.5 + 0.45 * length(q.d)::float8 / greatest(length(c.match_value), 1) END
                  FROM mcm.contact_method c, q
                 WHERE c.kind = 'phone' AND length(q.d) >= 4 AND strpos(c.match_value, q.d) > 0
                   AND (mcm.can_see_client_data(@userId, c.person_id) OR (c.is_current AND c.safety <> 'unsafe' AND c.kind IN ('phone', 'email')))
                UNION ALL
                SELECT c.person_id, 'email', c.value,
                       CASE WHEN c.match_value = q.t THEN 1.0
                            ELSE 0.4 + 0.5 * length(q.t)::float8 / greatest(length(c.match_value), 1) END
                  FROM mcm.contact_method c, q
                 WHERE c.kind = 'email' AND length(q.t) >= 3 AND strpos(c.match_value, q.t) > 0
                   AND (mcm.can_see_client_data(@userId, c.person_id) OR (c.is_current AND c.safety <> 'unsafe' AND c.kind IN ('phone', 'email')))
            ),
            best AS (
                SELECT DISTINCT ON (id) id, matched_on, matched_text, score
                  FROM hits
                 WHERE score >= @threshold
                 ORDER BY id, score DESC,
                          CASE matched_on WHEN 'name' THEN 0 WHEN 'other name' THEN 1 ELSE 2 END
            )
            SELECT p.id AS "Id", p.given_name AS "GivenName", p.family_name AS "FamilyName",
                   CASE WHEN mcm.can_see_client_data(@userId, p.id) THEN p.birth_date END AS "BirthDate",
                   CASE WHEN mcm.can_see_client_data(@userId, p.id) THEN p.birth_year END AS "BirthYear",
                   (SELECT l.name FROM mcm.person_language pl JOIN mcm.language l ON l.id = pl.language_id
                     WHERE pl.person_id = p.id AND pl.is_primary) AS "PrimaryLanguage",
                   p.interpreter_needed AND mcm.can_see_client_data(@userId, p.id) AS "InterpreterNeeded",
                   b.matched_on AS "MatchedOn", b.matched_text AS "MatchedText", b.score::float8 AS "Score",
                   mcm.can_see_pep_flag(@userId, p.id) AS "IsPep",
                   mcm.shows_do_not_disclose(@userId, p.id) AS "DoNotDisclose"
              FROM best b
              JOIN mcm.person p ON p.id = b.id
             WHERE p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
             ORDER BY b.score DESC, p.family_name, p.given_name
             LIMIT @limit
            """, new { userId = s.UserId, query, limit, threshold = SearchThreshold }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new PersonSearchData(r.Id, r.GivenName, r.FamilyName, AsDate(r.BirthDate),
            r.BirthYear, r.PrimaryLanguage, r.InterpreterNeeded, r.MatchedOn, r.MatchedText, r.Score, r.IsPep, r.DoNotDisclose))];
    }

    public async Task<IReadOnlyList<PersonDuplicateData>> FindDuplicatesAsync(DuplicateCheckData candidate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var names = candidate.Names.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
        if (names.Length == 0)
            return [];

        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<DuplicateRow>(s.Command("""
            WITH n AS (
                SELECT unnest(@names::text[]) AS name
            ),
            phones AS (
                SELECT DISTINCT mcm.phone_digits(x) AS d FROM unnest(@phones::text[]) AS x
                 WHERE length(mcm.phone_digits(x)) >= 7
            ),
            emails AS (
                SELECT DISTINCT mcm.search_text(x) AS e FROM unnest(@emails::text[]) AS x
                 WHERE mcm.search_text(x) <> ''
            ),
            cand AS (
                SELECT p.id, max(mcm.name_similarity(n.name, x.name)) AS name_score
                  FROM mcm.person p
                 CROSS JOIN LATERAL (
                        SELECT p.given_name || ' ' || p.family_name AS name
                        UNION ALL
                        SELECT a.name FROM mcm.person_alias a
                         WHERE a.person_id = p.id AND mcm.can_see_client_data(@userId, p.id)) AS x
                 CROSS JOIN n
                 WHERE p.merged_into IS NULL
                   AND (@exclude::uuid IS NULL OR p.id <> @exclude::uuid)
                   AND mcm.can_see_person(@userId, p.id)
                 GROUP BY p.id
            ),
            scored AS (
                SELECT p.id, p.given_name, p.family_name, p.birth_date, p.birth_year, c.name_score,
                       concat_ws('; ',
                           CASE WHEN @birthDate::date IS NOT NULL AND p.birth_date = @birthDate::date
                                 AND mcm.can_see_client_data(@userId, p.id)
                                THEN 'same date of birth' END,
                           CASE WHEN mcm.can_see_client_data(@userId, p.id)
                                 AND NOT (@birthDate::date IS NOT NULL AND p.birth_date IS NOT NULL)
                                 AND abs(coalesce(extract(year FROM p.birth_date)::int, p.birth_year)
                                         - coalesce(extract(year FROM @birthDate::date)::int, @birthYear::int)) <= 1
                                THEN 'about the same age' END,
                           CASE WHEN EXISTS (SELECT 1 FROM mcm.contact_method cm JOIN phones ON phones.d = cm.match_value
                                              WHERE cm.person_id = p.id AND cm.kind = 'phone'
                                                AND (mcm.can_see_client_data(@userId, p.id) OR (cm.is_current AND cm.safety <> 'unsafe' AND cm.kind IN ('phone', 'email'))))
                                THEN 'same phone' END,
                           CASE WHEN EXISTS (SELECT 1 FROM mcm.contact_method cm JOIN emails ON emails.e = cm.match_value
                                              WHERE cm.person_id = p.id AND cm.kind = 'email'
                                                AND (mcm.can_see_client_data(@userId, p.id) OR (cm.is_current AND cm.safety <> 'unsafe' AND cm.kind IN ('phone', 'email'))))
                                THEN 'same email' END,
                           CASE WHEN @nameAlone AND c.name_score >= 0.9 THEN 'same name' END) AS reasons
                  FROM cand c
                  JOIN mcm.person p ON p.id = c.id
                 WHERE c.name_score >= @threshold
            )
            SELECT id AS "Id", given_name AS "GivenName", family_name AS "FamilyName",
                   CASE WHEN mcm.can_see_client_data(@userId, id) THEN birth_date END AS "BirthDate",
                   CASE WHEN mcm.can_see_client_data(@userId, id) THEN birth_year END AS "BirthYear",
                   name_score::float8 AS "NameScore", reasons AS "Reasons",
                   mcm.can_see_pep_flag(@userId, id) AS "IsPep",
                   mcm.shows_do_not_disclose(@userId, id) AS "DoNotDisclose"
              FROM scored
             WHERE reasons <> ''
             ORDER BY name_score DESC, family_name, given_name
             LIMIT 20
            """,
            new
            {
                userId = s.UserId,
                names,
                phones = candidate.Phones.ToArray(),
                emails = candidate.Emails.ToArray(),
                exclude = candidate.ExcludePersonId,
                birthDate = DateOnlyArg(candidate.BirthDate),
                birthYear = candidate.BirthYear,
                threshold = DuplicateNameThreshold,
                nameAlone = candidate.NameAlone,
            }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new PersonDuplicateData(r.Id, r.GivenName, r.FamilyName, AsDate(r.BirthDate),
            r.BirthYear, r.NameScore, r.Reasons, r.IsPep, r.DoNotDisclose))];
    }

    public async Task<IReadOnlyList<LanguageData>> ListLanguagesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LanguageData>(s.Command("""
            SELECT id AS "Id", name AS "Name" FROM mcm.language
             WHERE NOT retired ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private async Task<Guid> InsertChildAsync(string sql, Guid personId, object values, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new DynamicParameters(values);
        args.Add("personId", personId);
        args.Add("userId", s.UserId);
        var id = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command(sql, args, ct))
            ?? throw new RecordNotFoundException("This person doesn't exist, or you can't change them.");
        await s.CommitAsync(ct);
        return id;
    }

    private async Task ChangeChildAsync(string sql, Guid personId, object values, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new DynamicParameters(values);
        args.Add("personId", personId);
        args.Add("userId", s.UserId);
        var count = await s.Connection.ExecuteAsync(s.Command(sql, args, ct));
        if (count != 1)
            throw new ConcurrencyException("Part of this person's record was changed or removed by someone else. Reload and try again.");
        await s.CommitAsync(ct);
    }

    private static DynamicParameters PersonArgs(PersonData person, Guid? userId)
    {
        var args = new DynamicParameters(new
        {
            person.Id,
            GivenName = person.GivenName.Trim(),
            FamilyName = person.FamilyName.Trim(),
            person.BirthYear,
            person.Gender,
            person.InterpreterNeeded,
            person.Notes,
            person.Version,
            person.DoNotDisclose,
            // PER-8: the reason goes with the flag.
            DoNotDiscloseReason = person.DoNotDisclose && !string.IsNullOrWhiteSpace(person.DoNotDiscloseReason)
                ? person.DoNotDiscloseReason.Trim() : null,
        });
        args.Add("BirthDate", DateOnlyArg(person.BirthDate));
        args.Add("userId", userId);
        return args;
    }

    /// <summary>A date as text, so no time zone conversion can shift it.</summary>
    private static string? DateOnlyArg(DateTime? value)
        => value?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTime? AsDate(DateTime? value)
        => value is { } v ? DateTime.SpecifyKind(v.Date, DateTimeKind.Unspecified) : null;

    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string GivenName { get; set; } = string.Empty;
        public string FamilyName { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public string? Gender { get; set; }
        public bool InterpreterNeeded { get; set; }
        public string? Notes { get; set; }
        public bool DoNotDisclose { get; set; }
        public string? DoNotDiscloseReason { get; set; }
        public long Version { get; set; }
        public bool ClientDataVisible { get; set; }
        public bool CanEdit { get; set; }
    }

    private sealed class SearchRow
    {
        public bool IsPep { get; set; }
        public bool DoNotDisclose { get; set; }
        public Guid Id { get; set; }
        public string GivenName { get; set; } = string.Empty;
        public string FamilyName { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public string? PrimaryLanguage { get; set; }
        public bool InterpreterNeeded { get; set; }
        public string MatchedOn { get; set; } = string.Empty;
        public string? MatchedText { get; set; }
        public double Score { get; set; }
    }

    private sealed class DuplicateRow
    {
        public bool IsPep { get; set; }
        public bool DoNotDisclose { get; set; }
        public Guid Id { get; set; }
        public string GivenName { get; set; } = string.Empty;
        public string FamilyName { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public double NameScore { get; set; }
        public string Reasons { get; set; } = string.Empty;
    }
}
