using Bogus;
using Dapper;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Fills a development or test database with fake users, cases, people, inquiries and activities (requirements AI-4). Every
/// name is generated; nothing comes from real people. Refuses to run unless the database is
/// marked development or test by the bootstrap script.
/// </summary>
public sealed class SyntheticDataGenerator(NpgsqlDataSource dataSource)
{
    public sealed record Result(int Users, int Cases, int Assignments, int People, int Inquiries = 0, int Activities = 0,
        int Tasks = 0, int Files = 0, int Tags = 0, int TeamMembers = 0, int Trainings = 0, int Screenings = 0, int References = 0, int Incidents = 0, int Milestones = 0, int Participants = 0, int CaseTags = 0, int Professionals = 0, int CaseActivities = 0, int Referrals = 0,
        int Relationships = 0, int DoNotDisclose = 0, int TimeEntries = 0, int Peps = 0)
    {
        /// <summary>Whether the run added nothing (every part was already there).</summary>
        public bool AddedNothing => Users == 0 && Cases == 0 && Assignments == 0 && People == 0 && Inquiries == 0 && Activities == 0
            && Tasks == 0 && Files == 0 && Tags == 0 && TeamMembers == 0
            && Trainings == 0 && Screenings == 0 && References == 0 && Incidents == 0 && Milestones == 0 && Participants == 0
            && CaseTags == 0 && Professionals == 0 && CaseActivities == 0 && Referrals == 0 && Relationships == 0
            && DoNotDisclose == 0 && TimeEntries == 0 && Peps == 0;
    }

    /// <summary>A sign-in user per role, so each role can be tried.</summary>
    private static readonly (string Label, string[] Roles)[] UserTemplates =
    [
        ("Director", ["director", "download", "export"]),
        ("Intake", ["intake"]),
        ("Case worker", ["case_worker"]),
        ("Case worker", ["case_worker"]),
        ("Case worker, read only on some cases", ["case_worker"]),
        ("Administrator", ["administrator"]),
        ("Reporter", ["reporter"]),
    ];

    public async Task<Result> RunAsync(int caseCount = 12, int seed = 20261213, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var environment = await DatabaseInfo.GetEnvironmentAsync(connection, ct);
        if (!DatabaseInfo.AllowsSyntheticData(environment))
            throw new InvalidOperationException(
                $"Refusing to write synthetic data: this database is marked '{environment ?? "(not set)"}'. " +
                "Only databases marked development or test may hold synthetic data.");

        // Each part is added once, when its tables are empty, so a database made by an earlier
        // stage gets the newer parts too.
        var addUsers = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.app_user", cancellationToken: ct)) == 0;
        var addPeople = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.person", cancellationToken: ct)) == 0;
        var addInquiries = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.inquiry", cancellationToken: ct)) == 0;
        var addTasks = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT (SELECT count(*) FROM mcm.task) + (SELECT count(*) FROM mcm.document)", cancellationToken: ct)) == 0;
        var addTags = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.tag", cancellationToken: ct)) == 0;
        var addTeam = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.person_affiliation", cancellationToken: ct)) == 0;
        var addTrainings = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT (SELECT count(*) FROM mcm.person_training) + (SELECT count(*) FROM mcm.position_requirement)", cancellationToken: ct)) == 0;
        var addScreenings = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT (SELECT count(*) FROM mcm.person_screening) + (SELECT count(*) FROM mcm.person_reference)", cancellationToken: ct)) == 0;
        var addMembers = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT (SELECT count(*) FROM mcm.person_incident) + (SELECT count(*) FROM mcm.person_milestone)", cancellationToken: ct)) == 0;
        var addParticipants = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.case_participant", cancellationToken: ct)) == 0;
        var addCaseTags = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.case_tag", cancellationToken: ct)) == 0;
        var addProfessionals = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.organization", cancellationToken: ct)) == 0;
        var addCaseActivities = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.activity WHERE case_id IS NOT NULL", cancellationToken: ct)) == 0;
        var addReferrals = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.referral", cancellationToken: ct)) == 0;
        var addRelationships = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.person_relationship", cancellationToken: ct)) == 0;
        var addHours = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM mcm.time_entry", cancellationToken: ct)) == 0;
        var addPeps = await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT (SELECT count(*) FROM mcm.pep) + (SELECT count(*) FROM mcm.pep_request)", cancellationToken: ct)) == 0;
        if (!addUsers && !addPeople && !addInquiries && !addTasks && !addTags && !addTeam && !addTrainings && !addScreenings && !addMembers && !addParticipants && !addCaseTags && !addProfessionals && !addCaseActivities && !addReferrals
            && !addRelationships && !addHours && !addPeps)
            return new Result(0, 0, 0, 0);

        await using var tx = await connection.BeginTransactionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('app.request_id', @r, true)", new { r = Guid.CreateVersion7().ToString() }, tx, cancellationToken: ct));

        var (users, cases, assignments) = addUsers
            ? await AddUsersAndCasesAsync(connection, tx, new Faker("en_US") { Random = new Randomizer(seed) }, caseCount, ct)
            : (0, 0, 0);
        var people = addPeople
            ? await SyntheticPeople.AddAsync(connection, tx, seed + 1, ct)
            : 0;
        var (inquiries, activities) = addInquiries
            ? await SyntheticInquiries.AddAsync(connection, tx, seed + 2, ct)
            : (0, 0);
        var (tasks, files) = addTasks
            ? await SyntheticTasksAndFiles.AddAsync(connection, tx, seed + 3, ct)
            : (0, 0);

        var tags = addTags ? await SyntheticTags.AddAsync(connection, tx, ct) : 0;
        var team = addTeam ? await SyntheticTeam.AddAsync(connection, tx, seed + 4, ct) : 0;
        var trainings = addTrainings ? await SyntheticTrainings.AddAsync(connection, tx, seed + 5, ct) : 0;
        var (screenings, references) = addScreenings ? await SyntheticScreenings.AddAsync(connection, tx, seed + 6, ct) : (0, 0);
        var (incidents, milestones) = addMembers ? await SyntheticMembers.AddAsync(connection, tx, seed + 7, ct) : (0, 0);
        // After the team, so case participants are never MCM's own people.
        var participants = addParticipants ? await SyntheticParticipants.AddAsync(connection, tx, seed + 8, ct) : 0;
        // After the tags.
        var caseTags = addCaseTags ? await SyntheticCaseTags.AddAsync(connection, tx, ct) : 0;
        // After the participants, so professionals aren't made case subjects or parents.
        var professionals = addProfessionals ? await SyntheticProfessionals.AddAsync(connection, tx, seed + 9, ct) : 0;
        // After the team (interpreters) and the cases.
        var caseActivities = addCaseActivities ? await SyntheticCaseActivities.AddAsync(connection, tx, seed + 10, ct) : 0;
        // After the professionals (organizations and their people) and the cases.
        var referrals = addReferrals ? await SyntheticReferrals.AddAsync(connection, tx, seed + 11, ct) : 0;
        // After the participants and the professionals (friends are people on no case and in no organization).
        var (relationships, doNotDisclose) = addRelationships ? await SyntheticRelationships.AddAsync(connection, tx, seed + 12, ct) : (0, 0);
        // After the team and the cases.
        var timeEntries = addHours ? await SyntheticHours.AddAsync(connection, tx, seed + 13, ct) : 0;
        // After the participants: a PEP turning up on another case is a new participant.
        var peps = addPeps ? await SyntheticPeps.AddAsync(connection, tx, ct) : 0;

        await tx.CommitAsync(ct);
        return new Result(users, cases, assignments, people, inquiries, activities, tasks, files, tags, team, trainings, screenings, references,
            incidents, milestones, participants, caseTags, professionals, caseActivities, referrals, relationships, doNotDisclose, timeEntries, peps);
    }

    private static async Task<(int Users, int Cases, int Assignments)> AddUsersAndCasesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Faker faker, int caseCount, CancellationToken ct)
    {
        var users = new List<(Guid Id, string[] Roles)>();
        foreach (var (label, roles) in UserTemplates)
        {
            var name = $"{faker.Name.FirstName()} {faker.Name.LastName()} ({label})";
            var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "INSERT INTO mcm.app_user (display_name, notice_email) VALUES (@name, @email) RETURNING id",
                new { name, email = $"{faker.Internet.UserName()}@example.org".ToLowerInvariant() }, tx, cancellationToken: ct));
            foreach (var role in roles)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@id, @role)",
                    new { id, role }, tx, cancellationToken: ct));
            }
            users.Add((id, roles));
        }

        var caseWorkers = users.Where(u => u.Roles.Contains("case_worker")).Select(u => u.Id).ToList();
        var readOnlyWorker = caseWorkers[^1];
        var categories = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.case_category WHERE NOT retired ORDER BY sort_order, name", transaction: tx, cancellationToken: ct))).ToList();
        var perDay = new Dictionary<DateOnly, int>();
        var assignments = 0;
        for (var i = 0; i < caseCount; i++)
        {
            var opened = faker.Date.Past(2, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            var day = McmTime.LocalDate(new DateTimeOffset(DateTime.SpecifyKind(opened, DateTimeKind.Utc)));
            perDay[day] = perDay.GetValueOrDefault(day) + 1;
            var number = $"{day:yy}-{day:MMdd}-{perDay[day]:00}";
            var closed = faker.Random.Bool(0.25f) ? opened.AddDays(faker.Random.Int(5, 200)) : (DateTime?)null;

            var caseId = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                """
                INSERT INTO mcm.case_file (number, status, opened_at, closed_at, opening_category_id, current_category_id,
                                           closing_category_id, missing_since, reported_on)
                VALUES (@number, @status, @opened, @closed, @category, @category,
                        CASE WHEN @status = 'closed' THEN @category END, @missingSince, @reportedOn) RETURNING id
                """,
                new
                {
                    number, status = closed is null ? "open" : "closed", opened, closed,
                    category = categories[i % categories.Count],
                    missingSince = day.AddDays(-faker.Random.Int(1, 20)),
                    reportedOn = day.AddDays(-faker.Random.Int(0, 1)),
                }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_at)
                VALUES (@caseId, NULL, 'open', 'Opened (synthetic)', @opened)
                """,
                new { caseId, opened }, tx, cancellationToken: ct));
            if (closed is not null)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.case_status_history (case_id, from_status, to_status, reason, changed_at)
                    VALUES (@caseId, 'open', 'closed', 'Closed (synthetic)', @closed)
                    """,
                    new { caseId, closed }, tx, cancellationToken: ct));
            }

            var lead = caseWorkers[i % (caseWorkers.Count - 1)];
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO mcm.case_assignment (case_id, user_id, access, is_lead) VALUES (@caseId, @lead, 'edit', true)",
                new { caseId, lead }, tx, cancellationToken: ct));
            assignments++;
            // The standard opening tasks the first case worker got (CASE-10), done around their due date:
            // the cases are weeks or months old, so open ones would only clutter everyone's overdue list.
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO mcm.task (title, notes, owner_user_id, due_on, priority, status, case_id, template_id,
                                      created_by_user, completed_at, completed_by)
                SELECT t.name, t.definition, @lead, (@opened AT TIME ZONE 'America/Chicago')::date + t.due_days, t.priority,
                       'done', @caseId, t.id, @lead,
                       least(@opened + make_interval(days => coalesce(t.due_days, 1)), now()), @lead
                  FROM mcm.case_task_template t
                 WHERE t.event = 'opened' AND NOT t.retired
                """,
                new { caseId, lead, opened }, tx, cancellationToken: ct));
            if (i % 3 == 0)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO mcm.case_assignment (case_id, user_id, access) VALUES (@caseId, @readOnlyWorker, 'read')",
                    new { caseId, readOnlyWorker }, tx, cancellationToken: ct));
                assignments++;
            }
        }

        return (users.Count, caseCount, assignments);
    }
}
