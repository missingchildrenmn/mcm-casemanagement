using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic trainings and position minimums (TEAM-13, TEAM-16), so the compliance report
/// (TEAM-24) has current, expiring, expired and missing rows to show.
/// </summary>
internal static class SyntheticTrainings
{
    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var types = (await connection.QueryAsync<(Guid Id, string Name, int? Months)>(new CommandDefinition(
            "SELECT id, name, validity_months FROM mcm.training_type", transaction: tx, cancellationToken: ct)))
            .ToDictionary(t => t.Name);
        var positions = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.affiliation_type", transaction: tx, cancellationToken: ct)))
            .ToDictionary(p => p.Name, p => p.Id);

        // Position minimums.
        (string Position, string Training)[] minimums =
        [
            ("Volunteer", "Volunteer orientation"),
            ("Volunteer", "Mandated reporter"),
            ("Family Support Person", "Trauma-informed care"),
            ("Family Support Person", "Mandated reporter"),
            ("Staff", "Mandated reporter"),
        ];
        foreach (var (position, training) in minimums)
            await Exec("INSERT INTO mcm.position_requirement (affiliation_type_id, training_type_id) VALUES (@p, @t)",
                new { p = positions[position], t = types[training].Id });

        // Each current team member gets some of what they need, at assorted ages.
        var people = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT DISTINCT a.person_id FROM mcm.person_affiliation a
             WHERE a.ended_on IS NULL ORDER BY a.person_id
            """, transaction: tx, cancellationToken: ct))).ToList();
        var count = 0;
        var today = DateTime.UtcNow.Date;
        foreach (var person in people)
        {
            await Add(person, "Volunteer orientation", today.AddDays(-random.Int(100, 1500)));
            if (random.Bool(0.85f))
            {
                // Mostly current; some expiring within the reminder period, some expired.
                var expires = random.WeightedRandom(new[] { 200, 15, -20 }, new[] { 0.7f, 0.15f, 0.15f });
                await Add(person, "Mandated reporter", today.AddDays(expires).AddMonths(-24));
            }
            if (random.Bool(0.4f))
                await Add(person, "Trauma-informed care", today.AddDays(-random.Int(30, 900)));
            if (random.Bool(0.3f))
                await Add(person, "CPR and first aid", today.AddDays(-random.Int(30, 900)));
        }
        return count;

        async Task Add(Guid person, string training, DateTime completed)
        {
            var type = types[training];
            DateTime? expires = type.Months is { } m ? completed.AddMonths(m) : null;
            await Exec("""
                INSERT INTO mcm.person_training (person_id, training_type_id, completed_on, expires_on, issuer)
                VALUES (@person, @type, @completed::date, @expires::date, @issuer)
                """, new
            {
                person, type = type.Id,
                completed = completed.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                expires = expires?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                issuer = training == "Volunteer orientation" ? "MCM" : "Synthetic Training Center",
            });
            count++;
        }

        Task Exec(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
    }
}
