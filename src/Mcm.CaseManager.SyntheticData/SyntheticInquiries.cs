using Bogus;
using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Fake inquiries and activities for trying the inquiry screens and review lists (INQ-1 to
/// INQ-10, ACT-1, HOME-1, HOME-2). Spread over the last two months, with a few in the last day
/// so the review lists and the tip window have something in them. Descriptions are generic
/// templates; callers and subjects are the synthetic people.
/// </summary>
internal static class SyntheticInquiries
{
    public const int InquiryCount = 40;

    private static readonly string[] HelpDescriptions =
    [
        "Caller says their teenager has not come home since Friday and is not answering texts.",
        "Parent asks how MCM can help; police report already filed.",
        "Relative reports a child taken out of state by the other parent against a custody order.",
        "Caller's daughter left with an older friend two days ago; school has not seen her since.",
        "Foster parent reports a youth missing from placement for the third time this year.",
    ];

    private static readonly string[] TipDescriptions =
    [
        "Caller thinks they saw a young person matching a flyer at a gas station.",
        "Anonymous caller says the person on the poster was at a house party last weekend.",
        "Caller saw a social media post that may show the missing person.",
        "Store employee reports a teen asking for help using the phone.",
    ];

    private static readonly string[] OtherDescriptions =
    [
        "Asked about volunteering opportunities.",
        "School counselor asked for safety presentation materials.",
        "Asked whether MCM works with families outside Minnesota.",
        "Wrong number; caller was looking for another agency.",
    ];

    private static readonly string[] Narratives =
    [
        "Returned the call and left a message asking them to call back.",
        "Spoke with the caller; went over what MCM can and can't do and next steps.",
        "Called the police department to confirm the report number; left a message for the investigator.",
        "Sent the family the intake checklist by email.",
        "Reviewed public social media for recent posts; nothing new found.",
        "Met with the parent at the library to go over the timeline.",
    ];

    private static readonly string[] Agencies =
        ["Minneapolis Police", "St. Paul Police", "Hennepin County Sheriff", "Ramsey County Sheriff", "Duluth Police"];

    public static async Task<(int Inquiries, int Activities)> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var f = new Faker("en_US") { Random = new Randomizer(seed) };
        var types = (await connection.QueryAsync<(Guid Id, string Code)>(new CommandDefinition(
            "SELECT id, code FROM mcm.inquiry_type WHERE code IS NOT NULL", transaction: tx, cancellationToken: ct)))
            .ToDictionary(t => t.Code, t => t.Id);
        var activityTypes = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.activity_type WHERE consent_service_id IS NULL AND code IS NULL ORDER BY sort_order", transaction: tx, cancellationToken: ct))).ToList();
        var workers = (await connection.QueryAsync<(Guid Id, string Role)>(new CommandDefinition(
            "SELECT user_id, role FROM mcm.app_user_role WHERE role IN ('intake', 'case_worker', 'director') ORDER BY user_id",
            transaction: tx, cancellationToken: ct))).ToList();
        var intake = workers.Where(w => w.Role == "intake").Select(w => w.Id).ToList();
        var everyone = workers.Select(w => w.Id).Distinct().ToList();
        var people = (await connection.QueryAsync<(Guid Id, string Name, string? Phone)>(new CommandDefinition(
            """
            SELECT p.id, concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')),
                   (SELECT c.value FROM mcm.contact_method c WHERE c.person_id = p.id AND c.kind = 'phone' LIMIT 1)
              FROM mcm.person p ORDER BY p.created_at, p.id
            """, transaction: tx, cancellationToken: ct))).ToList();
        if (intake.Count == 0 || everyone.Count == 0 || people.Count < 2)
            return (0, 0);

        var now = DateTimeOffset.UtcNow;
        var perDay = new Dictionary<DateOnly, int>();
        var received = new List<DateTimeOffset>();
        for (var i = 0; i < InquiryCount; i++)
        {
            // The last few are recent: inside the tip window and waiting for review.
            var at = i >= InquiryCount - 5
                ? now.AddHours(-f.Random.Double(1, 40))
                : now.AddDays(-f.Random.Double(2, 60));
            received.Add(new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, TimeSpan.Zero));
        }
        received.Sort();

        var activities = 0;
        for (var i = 0; i < received.Count; i++)
        {
            var receivedAt = received[i];
            var recent = receivedAt > now.AddDays(-2);
            var code = f.Random.WeightedRandom(
                ["help_request", "tip", "question", "other", "unclassified"],
                recent ? [0.3f, 0.3f, 0.1f, 0.05f, 0.25f] : [0.45f, 0.3f, 0.15f, 0.08f, 0.02f]);
            var firstCode = code != "unclassified" && f.Random.Bool(0.2f) ? "unclassified" : code;
            var day = McmTime.LocalDate(receivedAt);
            perDay[day] = perDay.GetValueOrDefault(day) + 1;
            var number = $"I-{day:yy}-{day:MMdd}-{perDay[day]:00}";
            var recordedBy = f.Random.ListItem(intake);

            var caller = f.Random.Bool(0.6f) ? people[f.Random.Int(0, people.Count - 1)] : default;
            var anonymous = caller == default && f.Random.Bool(0.4f);
            var closed = !recent && f.Random.Bool(0.4f);
            var description = code switch
            {
                "help_request" => f.Random.ArrayElement(HelpDescriptions),
                "tip" => f.Random.ArrayElement(TipDescriptions),
                _ => f.Random.ArrayElement(OtherDescriptions),
            };
            var hasPolice = code == "help_request" && f.Random.Bool(0.5f);

            var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                """
                INSERT INTO mcm.inquiry (number, received_at, channel, type_id, first_type_id, recorded_at, recorded_by,
                                         caller_name, caller_phone, caller_person_id, about_name, about_age,
                                         police_agency, police_case_number, description, description_source,
                                         status, closed_at)
                VALUES (@number, @receivedAt, @channel, @typeId, @firstTypeId, @recordedAt, @recordedBy,
                        @callerName, @callerPhone, @callerPersonId, @aboutName, @aboutAge,
                        @policeAgency, @policeCaseNumber, @description, 'caller',
                        @status, @closedAt)
                RETURNING id
                """,
                new
                {
                    number,
                    receivedAt,
                    channel = f.Random.WeightedRandom(["phone", "email", "web", "in_person"], [0.7f, 0.15f, 0.1f, 0.05f]),
                    typeId = types[code],
                    firstTypeId = types[firstCode],
                    recordedAt = receivedAt.AddMinutes(f.Random.Int(1, 90)) is var r && r < now ? r : now,
                    recordedBy,
                    callerName = anonymous ? null : caller == default ? f.Name.FullName() : caller.Name,
                    callerPhone = anonymous ? null : caller == default ? $"612-555-01{f.Random.Int(0, 99):00}" : caller.Phone,
                    callerPersonId = caller == default ? (Guid?)null : caller.Id,
                    aboutName = code is "help_request" or "tip" ? f.Name.FirstName() + " " + f.Name.LastName() : null,
                    aboutAge = code is "help_request" or "tip" && f.Random.Bool(0.6f) ? $"{f.Random.Int(11, 17)}" : null,
                    policeAgency = hasPolice ? f.Random.ArrayElement(Agencies) : null,
                    policeCaseNumber = hasPolice ? $"{receivedAt:yy}-{f.Random.Int(100000, 999999)}" : null,
                    description,
                    status = closed ? "closed" : "open",
                    closedAt = closed ? receivedAt.AddDays(f.Random.Int(1, 10)) is var c && c < now ? c : now : (DateTimeOffset?)null,
                },
                tx, cancellationToken: ct));

            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO mcm.inquiry_status_history (inquiry_id, to_status, changed_at, changed_by) VALUES (@id, 'open', @receivedAt, @recordedBy)",
                new { id, receivedAt, recordedBy }, tx, cancellationToken: ct));
            if (closed)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.inquiry_status_history (inquiry_id, from_status, to_status, reason, changed_at, changed_by)
                    SELECT id, 'open', 'closed', 'Resolved on follow-up.', closed_at, @recordedBy FROM mcm.inquiry WHERE id = @id
                    """,
                    new { id, recordedBy }, tx, cancellationToken: ct));
            }

            if (code == "help_request")
            {
                var subject = f.Random.Bool(0.5f) ? people[f.Random.Int(0, people.Count - 1)].Id : (Guid?)null;
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.inquiry_help_request (inquiry_id, subject_person_id, last_contact, last_contact_source,
                                                          priority, assigned_user_id, disposition)
                    VALUES (@id, @subject, @lastContact, 'caller', @priority, @assigned, @disposition)
                    """,
                    new
                    {
                        id,
                        subject = subject == caller.Id ? null : subject,
                        lastContact = $"Last texted the family {f.Random.Int(1, 9)} days before the call.",
                        priority = f.Random.ArrayElement(new[] { "urgent", "high", "normal", "normal", "low" }),
                        assigned = f.Random.Bool(0.7f) ? f.Random.ListItem(everyone) : (Guid?)null,
                        disposition = closed ? f.Random.ArrayElement(new[] { "information_given", "referred", "insufficient_information" }) : null,
                    },
                    tx, cancellationToken: ct));
            }
            else if (code == "tip")
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.inquiry_tip (inquiry_id, information_at, information_approximate, information_when_text,
                                                 information_where, verification, follow_up_user_id)
                    VALUES (@id, @informationAt, @approximate, @whenText, @where, @verification, @followUp)
                    """,
                    new
                    {
                        id,
                        informationAt = receivedAt.AddDays(-f.Random.Int(0, 20)),
                        approximate = f.Random.Bool(0.5f),
                        whenText = f.Random.Bool(0.3f) ? "about three weeks ago" : null,
                        where = $"Near {f.Address.StreetName()} in {f.Random.ArrayElement(new[] { "Minneapolis", "St. Paul", "Bloomington", "Rochester", "St. Cloud" })}",
                        verification = recent ? "unverified" : f.Random.ArrayElement(new[] { "unverified", "corroborated", "discounted", "could_not_verify" }),
                        followUp = f.Random.Bool(0.6f) ? f.Random.ListItem(everyone) : (Guid?)null,
                    },
                    tx, cancellationToken: ct));
            }

            var activityCount = code == "help_request" ? f.Random.Int(1, 3) : f.Random.Int(0, 1);
            for (var a = 0; a < activityCount; a++)
            {
                var occurred = receivedAt.AddHours(f.Random.Double(0.5, 72));
                if (occurred > now)
                    occurred = now.AddMinutes(-5);
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.activity (inquiry_id, type_id, occurred_at, duration_minutes, participants, narrative,
                                              next_steps, information_source, recorded_by)
                    VALUES (@id, @typeId, @occurred, @minutes, @participants, @narrative, @nextSteps, 'caller', @by)
                    """,
                    new
                    {
                        id,
                        typeId = f.Random.ListItem(activityTypes),
                        occurred,
                        minutes = f.Random.ArrayElement(new int?[] { 5, 10, 15, 30, 45, 60, null }),
                        participants = f.Random.Bool(0.5f) ? "Caller" : null,
                        narrative = f.Random.ArrayElement(Narratives),
                        nextSteps = f.Random.Bool(0.4f) ? "Call back in two days." : null,
                        by = f.Random.ListItem(everyone),
                    },
                    tx, cancellationToken: ct));
                activities++;
            }
        }

        return (received.Count, activities);
    }
}
