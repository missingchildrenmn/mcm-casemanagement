using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic team members (PER-12, TEAM-1 to TEAM-5): the sign-in users get their own person
/// records, a few more volunteers who don't use the system are added, and one person already on
/// record as a client becomes a former volunteer, so the protected-history rules (TEAM-8) have
/// something to show. Every name is generated.
/// </summary>
internal static class SyntheticTeam
{
    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var faker = new Faker("en_US") { Random = random };

        var positions = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.affiliation_type", transaction: tx, cancellationToken: ct))).ToDictionary(p => p.Name, p => p.Id);
        var skills = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.skill ORDER BY sort_order", transaction: tx, cancellationToken: ct))).ToList();
        var languages = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.language WHERE NOT retired", transaction: tx, cancellationToken: ct))).ToDictionary(l => l.Name, l => l.Id);
        string[] secondLanguages = ["Spanish", "Somali", "Hmong", "Vietnamese"];

        var members = 0;

        // Users who work with records get a person record of their own (TEAM-11).
        var users = (await connection.QueryAsync<(Guid Id, string Name, bool IsDirector)>(new CommandDefinition("""
            SELECT u.id, u.display_name, bool_or(r.role = 'director')
              FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id
             WHERE u.person_id IS NULL AND r.role IN ('director', 'intake', 'case_worker')
             GROUP BY u.id, u.display_name
             ORDER BY u.display_name
            """, transaction: tx, cancellationToken: ct))).ToList();
        foreach (var (userId, displayName, isDirector) in users)
        {
            var name = displayName.Split(" (")[0].Split(' ', 2);
            var personId = await AddMemberAsync(name[0], name.Length > 1 ? name[1] : "Volunteer", isDirector ? "Staff" : "Volunteer");
            await Exec("UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId });
        }

        // Volunteers who don't use the system (TEAM-1).
        for (var i = 0; i < 6; i++)
            await AddMemberAsync(faker.Name.FirstName(), faker.Name.LastName(), i == 0 ? "Board member" : i == 1 ? "Family Support Person" : "Volunteer");

        // A client on record who later volunteered, then stopped: their history is protected (TEAM-8, TEAM-12).
        var former = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT i.caller_person_id FROM mcm.inquiry i
             WHERE i.caller_person_id IS NOT NULL
               AND NOT EXISTS (SELECT 1 FROM mcm.person_affiliation a WHERE a.person_id = i.caller_person_id)
             ORDER BY i.received_at LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        if (former is { } formerId)
        {
            await Exec("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on, ended_on, notes)
                VALUES (@formerId, @type, current_date - 700, current_date - 200, 'Helped with flyer runs.')
                """, new { formerId, type = positions["Volunteer"] });
            members++;
        }

        return members;

        async Task<Guid> AddMemberAsync(string given, string family, string position)
        {
            var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                "INSERT INTO mcm.person (given_name, family_name) VALUES (@given, @family) RETURNING id",
                new { given, family }, tx, cancellationToken: ct));
            await Exec("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
                VALUES (@id, @type, current_date - @days)
                """, new { id, type = positions[position], days = random.Int(60, 2000) });
            if (position == "Family Support Person")
                await Exec("""
                    INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
                    VALUES (@id, @type, current_date - 400)
                    """, new { id, type = positions["Volunteer"] });
            await Exec("INSERT INTO mcm.person_language (person_id, language_id, is_primary) VALUES (@id, @lang, true)",
                new { id, lang = languages["English"] });
            if (random.Bool(0.5f))
                await Exec("INSERT INTO mcm.person_language (person_id, language_id, can_interpret) VALUES (@id, @lang, @interpret)",
                    new { id, lang = languages[random.ArrayElement(secondLanguages)], interpret = random.Bool(0.6f) });
            foreach (var skill in random.Shuffle(skills).Take(random.Int(0, 2)))
                await Exec("INSERT INTO mcm.person_skill (person_id, skill_id) VALUES (@id, @skill)", new { id, skill });
            await Exec("""
                INSERT INTO mcm.contact_method (person_id, kind, value, safety, is_preferred)
                VALUES (@id, 'email', @email, 'safe', true)
                """, new { id, email = $"{faker.Internet.UserName(given, family)}@example.org".ToLowerInvariant() });
            members++;
            return id;
        }

        Task Exec(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
    }
}
