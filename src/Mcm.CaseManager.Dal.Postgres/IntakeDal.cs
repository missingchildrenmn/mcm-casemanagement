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
            SELECT i.id AS "Id", i.number AS "Number", coalesce(t.code IN ('intake', 'help_request'), false) AS "TakesDecision",
                   i.about_name AS "AboutName", i.police_agency AS "PoliceAgency",
                   i.police_case_number AS "PoliceCaseNumber",
                   EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.decision = 'accept') AS "HasAcceptedIntake"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE i.id = @inquiryId AND mcm.can_see_inquiry(@userId, i.id)
            """, new { inquiryId, userId = s.UserId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var form = await FormAsync(s, inquiryId, ct);
        await s.CommitAsync(ct);
        return new IntakeInquiryData(row.Id, row.Number, row.TakesDecision, row.AboutName,
            row.PoliceAgency, row.PoliceCaseNumber, row.HasAcceptedIntake,
            form.MissingOn, form.NameNeeded, form.People);
    }

    /// <summary>What accepting would put on the case from the intake form, besides the linked people.</summary>
    private sealed record Form(
        IntakeFormData? Data, Guid? SubjectPersonId, int? BirthYear, DateOnly? MissingOn, string? NameNeeded, IReadOnlyList<IntakePersonData> People);

    private static async Task<Form> FormAsync(DbSession s, Guid inquiryId, CancellationToken ct)
    {
        var linked = await s.Connection.QuerySingleAsync<LinkedRow>(s.Command("""
            SELECT i.received_at AS "ReceivedAt", i.about_age AS "AboutAge", coalesce(t.code = 'intake', false) AS "IsIntake",
                   (SELECT p.id FROM mcm.inquiry_help_request h JOIN mcm.person p ON p.id = h.subject_person_id AND p.merged_into IS NULL
                     WHERE h.inquiry_id = i.id) AS "SubjectPersonId",
                   CASE WHEN mcm.can_see_tip_source(@userId, i.id) AND mcm.can_see_client_data(@userId, cp.id) THEN cp.id END AS "CallerPersonId",
                   nullif(btrim(cp.given_name || ' ' || cp.family_name), '') AS "CallerPersonName"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
              LEFT JOIN mcm.person cp ON cp.id = i.caller_person_id AND cp.merged_into IS NULL
             WHERE i.id = @inquiryId
            """, new { inquiryId, userId = s.UserId }, ct));
        var data = await InquiryDal.GetIntakeFormAsync(s, inquiryId, ct);
        if (data is null)
            return new Form(null, linked.SubjectPersonId, null, null,
                linked.IsIntake && linked.SubjectPersonId is null ? IntakeDecisions.NameNeeded : null, []);

        var people = new List<IntakePersonData>();
        var given = string.Join(' ', new[] { data.GivenName, data.MiddleName }.Where(x => x is not null));
        // As long as a first name on a person record may be.
        given = given.Length > 100 ? given[..100].TrimEnd() : given;
        var named = given.Length > 0 || data.FamilyName is not null;
        var birthYear = data.BirthDate is null ? BirthYear(linked.AboutAge, data.MissingOn ?? linked.ReceivedAt) : null;
        if (linked.SubjectPersonId is null && named)
            people.Add(new IntakePersonData(IntakePersonKinds.Subject, null, given, data.FamilyName ?? string.Empty,
                data.BirthDate, birthYear, null, null, null, null));
        var requesterNamed = data.RequesterGivenName is not null || data.RequesterFamilyName is not null;
        var requesterKnown = requesterNamed
            || new[] { data.RequesterAddress, data.RequesterPhone, data.RequesterEmail, data.RequesterRelation }.Any(v => v is not null);
        // Without a name on the form, a caller linked to a person record is who it is.
        if (requesterNamed || (requesterKnown && linked.CallerPersonId is not null))
            people.Add(new IntakePersonData(IntakePersonKinds.Requester, null,
                requesterNamed ? data.RequesterGivenName ?? string.Empty : linked.CallerPersonName ?? string.Empty,
                data.RequesterFamilyName ?? string.Empty, null, null, data.RequesterAddress, data.RequesterPhone, data.RequesterEmail,
                data.RequesterRelation, linked.CallerPersonId, linked.CallerPersonId is null ? null : linked.CallerPersonName, Unnamed: !requesterNamed));
        people.AddRange(data.Contacts.Select(c => new IntakePersonData(IntakePersonKinds.Permitted, c.Id, c.GivenName ?? string.Empty,
            c.FamilyName ?? string.Empty, null, null, c.Address, c.Phone, c.Email, c.Relation)));
        // The same name twice on the form: PER-5 applies between them too.
        for (var i = 1; i < people.Count; i++)
        {
            var name = NameOf(people[i]);
            people[i] = people[i] with { Earlier = people.Take(i).FirstOrDefault(p => NameOf(p) == name) };
        }
        var missingOn = data.MissingOn ?? (data.Details.LastSeenAt is { } seen ? McmTime.LocalDate(seen).ToDateTime(TimeOnly.MinValue) : null);
        return new Form(data, linked.SubjectPersonId, birthYear, missingOn is { } day ? DateOnly.FromDateTime(day) : null,
            linked.SubjectPersonId is null && !named ? IntakeDecisions.NameNeeded
                : requesterKnown && !requesterNamed && linked.CallerPersonId is null ? IntakeDecisions.RequesterNameNeeded : null,
            people);
    }

    private static string NameOf(IntakePersonData person)
        => string.Join(' ', $"{person.GivenName} {person.FamilyName}".Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>The year someone of the age given was born, when the age is just a number.</summary>
    private static int? BirthYear(string? age, DateTime asOf)
        => int.TryParse(age?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var years) && years is > 0 and < 120
            ? asOf.Year - years : null;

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
            SELECT i.id AS "Id", i.number AS "Number", coalesce(t.code IN ('intake', 'help_request'), false) AS "TakesDecision",
                   EXISTS (SELECT 1 FROM mcm.intake x WHERE x.inquiry_id = i.id AND x.decision = 'accept') AS "HasAcceptedIntake"
              FROM mcm.inquiry i
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE i.id = @id AND mcm.can_see_inquiry(@userId, i.id)
               -- The form being saved at the same moment is waited for, and is refused once this is recorded.
               FOR UPDATE OF i
            """, new { id = intake.InquiryId, userId = s.UserId }, ct))
            ?? throw new RecordNotFoundException("That inquiry doesn't exist, or you can't see it.");
        if (!inquiry.TakesDecision)
            throw new ChangeRefusedException(IntakeDecisions.WrongType);

        Guid? caseId = null;
        string? caseNumber = null;
        if (intake.Decision == IntakeDecisions.Accept)
        {
            if (inquiry.HasAcceptedIntake)
                throw new ChangeRefusedException("This inquiry already opened a case.");
            if (intake.OpeningCategoryId is not { } category || !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.case_category WHERE id = @category AND NOT retired)", new { category }, ct)))
                throw new ChangeRefusedException("Choose the case's category (CASE-12).");
            (caseId, caseNumber) = await OpenCaseAsync(s, category, intake.MissingSince, intake.ReportedOn, ct);
            await CarryOverAsync(s, intake, inquiry.Number, caseId.Value, ct);
            // A page that had the inquiry open before this is out of date now, and mustn't save over it.
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.inquiry SET updated_at = now() WHERE id = @id", new { id = intake.InquiryId }, ct));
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

    /// <summary>Opens a case numbered for today in MCM's time zone (CASE-2, <see cref="CaseNumbers"/>).</summary>
    private static async Task<(Guid Id, string Number)> OpenCaseAsync(
        DbSession s, Guid category, DateOnly? missingSince, DateOnly? reportedOn, CancellationToken ct)
    {
        await CaseNumbers.LockAsync(s, ct);
        var now = DateTimeOffset.UtcNow;
        var number = await CaseNumbers.NextAsync(s, McmTime.LocalDate(now), ct);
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
    /// What the inquiry already knows goes on the new case: its subject as the subject, the caller
    /// (when linked to a person) as the reporting party (CASE-4), the police case number as the
    /// law-enforcement reference (INQ-6, CASE-6), and everything on the intake form (INQ-13).
    /// </summary>
    private async Task CarryOverAsync(DbSession s, IntakeData intake, string inquiryNumber, Guid caseId, CancellationToken ct)
    {
        var inquiryId = intake.InquiryId;
        var form = await FormAsync(s, inquiryId, ct);
        if (form.NameNeeded is { } needed)
            throw new ChangeRefusedException(needed);
        // Who each person on the form is was chosen on the page: if the form changed since, choose again.
        var choices = intake.People ?? [];
        if (choices.Count != form.People.Count
            || form.People.Any(p => choices.Count(c => c.Key == p.Key) != 1))
            throw new ConcurrencyException("The people on the intake form changed after you opened this page. Reload it, then record the decision again.");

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

        var subjectId = form.SubjectPersonId;
        var placed = new Dictionary<(string, Guid?), Guid>();
        foreach (var person in form.People)
        {
            var choice = choices.Single(c => c.Key == person.Key);
            var chosen = choice.SameAsEarlier && person.Earlier is { } earlier ? placed[(earlier.Kind, earlier.ContactId)] : choice.PersonId;
            var personId = await PutOnCaseAsync(s, person, chosen, form.Data!, caseId, ct);
            placed[(person.Kind, person.ContactId)] = personId;
            if (person.Kind == IntakePersonKinds.Subject)
                subjectId = personId;
        }
        if (form.Data is { } data)
        {
            if (subjectId is { } subject)
            {
                if (form.SubjectPersonId is null)
                    // The inquiry is now about a person on record, so it shows in their history (HOME-1).
                    await s.Connection.ExecuteAsync(s.Command("""
                        INSERT INTO mcm.inquiry_help_request (inquiry_id, subject_person_id) VALUES (@inquiryId, @subject)
                        ON CONFLICT (inquiry_id) DO UPDATE SET subject_person_id = excluded.subject_person_id
                        """, new { inquiryId, subject }, ct));
                else
                    await FillInAsync(s, subject, SubjectOf(data) with { BirthYear = form.BirthYear }, ct);
                await s.Connection.ExecuteAsync(s.Command($"""
                    INSERT INTO mcm.missing_person_profile (case_id, person_id, from_intake, {DetailsSql.Columns})
                    SELECT @caseId, @subject, true, {DetailsSql.Columns}
                      FROM mcm.inquiry_intake_form f WHERE f.inquiry_id = @inquiryId AND {DetailsSql.AnyFilled("f")}
                    """, new { caseId, subject, inquiryId }, ct));
                await AddVehicleAsync(s, subject, data, inquiryNumber, ct);
            }
            await AddReferenceAsync(s, caseId, ExternalReferenceKinds.Ncic, data.NcicNumber, ct);
            await AddReferenceAsync(s, caseId, ExternalReferenceKinds.Ncmec, data.NcmecNumber, ct);
        }
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.external_reference (case_id, kind, agency, reference_number, notes)
            SELECT @caseId, 'law_enforcement',
                   coalesce(nullif(btrim(i.police_agency), ''),
                            -- Without a number the agency says what this is.
                            CASE WHEN btrim(coalesce(i.police_case_number, '')) = '' THEN 'Agency not given' END),
                   nullif(left(btrim(i.police_case_number), 100), ''), @notes
              FROM mcm.inquiry i
             WHERE i.id = @inquiryId
               AND (btrim(coalesce(i.police_case_number, '')) <> '' OR btrim(coalesce(i.police_agency, '')) <> '' OR @notes IS NOT NULL)
            """, new { caseId, inquiryId, notes = PoliceNotes(form.Data) }, ct));
    }

    /// <summary>The officer, the agency's address and the other jurisdictions, for the reference's notes.</summary>
    private static string? PoliceNotes(IntakeFormData? form)
    {
        if (form is null)
            return null;
        var parts = new[]
        {
            Part("Officer or detective", form.OfficerName), Part("Phone", form.OfficerPhone),
            Part("Address", form.AgencyAddress), Part("Additional jurisdictions", form.AdditionalJurisdictions),
        };
        var text = string.Join("; ", parts.Where(p => p is not null));
        return text.Length == 0 ? null : text;
    }

    private static string? Part(string label, string? value) => value is null ? null : $"{label}: {value}";

    private static async Task AddReferenceAsync(DbSession s, Guid caseId, string kind, string? number, CancellationToken ct)
    {
        if (number is not null)
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.external_reference (case_id, kind, reference_number) VALUES (@caseId, @kind, @number)",
                new { caseId, kind, number }, ct));
    }

    /// <summary>The vehicle goes on the missing person's record (LINK-1), unless its plate is there already.</summary>
    private async Task AddVehicleAsync(DbSession s, Guid personId, IntakeFormData form, string inquiryNumber, CancellationToken ct)
    {
        if (new[] { form.VehicleYear, form.VehicleMake, form.VehicleModel, form.VehicleColor, form.VehiclePlate, form.VehiclePlateState }.All(v => v is null))
            return;
        if (form.VehiclePlate is not null && await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.person_vehicle WHERE person_id = @personId
                                  AND plate_match = nullif(upper(regexp_replace(@plate, '[^A-Za-z0-9]', '', 'g')), ''))
                """, new { personId, plate = form.VehiclePlate }, ct)))
            return;
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.can_edit_person(@userId, @personId)", new { userId = s.UserId, personId }, ct)))
            throw new ChangeRefusedException("You can't change the missing person's record, so the vehicle on the form can't be put on it. Ask a Director to record this decision.");
        // A vehicle is described by its make, model or plate; a caller may only know the color.
        var described = form.VehicleMake ?? form.VehicleModel ?? form.VehiclePlate;
        await new VehicleDal(sessions).AddAsync(new VehicleUpdate(Guid.Empty, personId, form.VehicleMake,
            described is null ? "(make and model not given)" : form.VehicleModel, form.VehicleColor, form.VehiclePlate,
            form.VehiclePlateState, $"From the intake form of inquiry {inquiryNumber}.", 0, form.VehicleYear), ct);
    }

    private static PersonData SubjectOf(IntakeFormData form, IntakePersonData? person = null) => new(
        Guid.Empty, person?.GivenName ?? string.Empty, person?.FamilyName ?? string.Empty, form.BirthDate, person?.BirthYear,
        Gender(form.Details), false, null, 0, [], [], []);

    /// <summary>
    /// The record's gender, only when the form leaves no doubt: the gender identity decides when it
    /// is given, and anything but plainly female or male is left for a person to record.
    /// </summary>
    private static string? Gender(MissingPersonDetails details) => (details.GenderIdentity ?? details.Sex)?.Trim().ToLowerInvariant() switch
    {
        "female" or "f" or "girl" or "woman" => "female",
        "male" or "m" or "boy" or "man" => "male",
        _ => null,
    };

    /// <summary>
    /// Puts someone on the form on the case: the person chosen for them, or a new one. What the
    /// form knows and their record doesn't is added to the record.
    /// </summary>
    private async Task<Guid> PutOnCaseAsync(DbSession s, IntakePersonData person, Guid? chosen, IntakeFormData form, Guid caseId, CancellationToken ct)
    {
        var known = person.Kind == IntakePersonKinds.Subject
            ? SubjectOf(form, person)
            : new PersonData(Guid.Empty, person.GivenName, person.FamilyName, null, null, null, false, null, 0, [], [], []);
        known = known with
        {
            ContactMethods =
            [
                .. new[] { ("phone", person.Phone), ("email", person.Email), ("address", person.Address) }
                    .Where(c => c.Item2 is not null)
                    // Nobody has said yet whether it is safe to use (PER-3).
                    .Select(c => new ContactMethodData(Guid.Empty, c.Item1, c.Item2!, "unknown", null, false, true)),
            ],
        };
        if (chosen is null && person.Unnamed)
            throw new ChangeRefusedException(IntakeDecisions.RequesterNameNeeded);
        Guid personId;
        if (chosen is { } existing)
        {
            // As when adding a participant: only someone whose client side the user may see (TEAM-9,
            // TEAM-11), and never someone who uses the app, whom only a Director adds.
            if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                    SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @existing AND merged_into IS NULL)
                       AND mcm.can_see_client_data(@userId, @existing)
                    """, new { existing, userId = s.UserId }, ct)))
                throw new ChangeRefusedException("One of the people chosen doesn't exist any more, or you can't add them. Choose again.");
            if (await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                    "SELECT EXISTS (SELECT 1 FROM mcm.app_user WHERE person_id = @existing)", new { existing }, ct)))
                throw new ChangeRefusedException("One of the people chosen uses this app, so only a Director can add them to a case (TEAM-11). Take them off the form, and ask a Director to add them once the case is open.");
            personId = existing;
            await FillInAsync(s, personId, known, ct);
        }
        else
        {
            var people = new PersonDal(sessions);
            (personId, _) = await people.InsertAsync(known, ct);
            foreach (var contact in known.ContactMethods)
                await people.InsertContactMethodAsync(personId, contact, ct);
        }
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.case_participant (case_id, person_id, role, notes) VALUES (@caseId, @personId, @role, @notes)
            ON CONFLICT (case_id, person_id, role) DO UPDATE SET notes = coalesce(mcm.case_participant.notes, excluded.notes)
            """, new { caseId, personId, role = IntakePersonKinds.Role(person.Kind), notes = Part("Relation to the missing person", person.Relation) }, ct));
        return personId;
    }

    /// <summary>Adds what the form knows to an existing record where it has nothing; it never changes what is there.</summary>
    private async Task FillInAsync(DbSession s, Guid personId, PersonData known, CancellationToken ct)
    {
        var dal = new PersonDal(sessions);
        if (await dal.GetAsync(personId, ct) is not { CanEdit: true, ClientDataVisible: true } person)
            return;
        var filled = person;
        if (person.BirthDate is null && person.BirthYear is null)
            filled = filled with { BirthDate = known.BirthDate, BirthYear = known.BirthDate is null ? known.BirthYear : null };
        if (string.IsNullOrEmpty(person.Gender))
            filled = filled with { Gender = known.Gender };
        if ((filled.BirthDate, filled.BirthYear, filled.Gender ?? string.Empty) != (person.BirthDate, person.BirthYear, person.Gender ?? string.Empty))
            await dal.UpdateAsync(filled, ct);
        foreach (var contact in known.ContactMethods.Where(c => !person.ContactMethods.Any(o => o.Kind == c.Kind && Same(c.Kind, o.Value, c.Value))))
            await dal.InsertContactMethodAsync(personId, contact, ct);
    }

    /// <summary>The same phone in another format, or the same text in another case.</summary>
    private static bool Same(string kind, string one, string other)
    {
        static string Digits(string text)
        {
            var digits = string.Concat(text.Where(char.IsAsciiDigit));
            return digits.Length == 11 && digits[0] == '1' ? digits[1..] : digits;
        }
        return kind == "phone" && Digits(one).Length > 0
            ? Digits(one) == Digits(other)
            : string.Equals(one.Trim(), other.Trim(), StringComparison.OrdinalIgnoreCase);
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
        public bool TakesDecision { get; set; }
        public string? AboutName { get; set; }
        public string? PoliceAgency { get; set; }
        public string? PoliceCaseNumber { get; set; }
        public bool HasAcceptedIntake { get; set; }
    }

    private sealed class LinkedRow
    {
        public DateTime ReceivedAt { get; set; }
        public string? AboutAge { get; set; }
        public bool IsIntake { get; set; }
        public Guid? SubjectPersonId { get; set; }
        public Guid? CallerPersonId { get; set; }
        public string? CallerPersonName { get; set; }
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
