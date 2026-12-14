using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic screenings and reference letters (TEAM-17, TEAM-22), so the screening overview
/// (TEAM-20) has cleared, pending, needs-review, expiring, expired and missing rows, and people
/// with too few references.
/// </summary>
internal static class SyntheticScreenings
{
    public static async Task<(int Screenings, int References)> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var faker = new Faker("en_US") { Random = new Randomizer(seed) };
        var random = faker.Random;
        var types = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.screening_type", transaction: tx, cancellationToken: ct)))
            .ToDictionary(t => t.Name, t => t.Id);
        var people = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT DISTINCT a.person_id FROM mcm.person_affiliation a
              JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id AND t.is_team
             WHERE a.ended_on IS NULL ORDER BY a.person_id
            """, transaction: tx, cancellationToken: ct))).ToList();
        var today = DateTime.UtcNow.Date;
        int screenings = 0, references = 0;
        foreach (var person in people)
        {
            // Some have nothing yet, so the overview shows someone with no screening.
            if (random.Bool(0.1f))
                continue;
            var completed = today.AddDays(-random.Int(20, 1000));
            // MCM's validity policy isn't set (TEAM-19): an expiry is entered by hand, with a reason.
            var expiresIn = random.WeightedRandom(new int?[] { null, 400, 12, -15 }, new[] { 0.5f, 0.3f, 0.1f, 0.1f });
            await AddScreening(person, "Criminal background check", completed.AddDays(-10), completed, "cleared",
                expiresIn is { } days ? today.AddDays(days) : null);
            if (random.Bool(0.7f))
            {
                var status = random.WeightedRandom(new[] { "cleared", "pending", "needs_review" }, new[] { 0.7f, 0.2f, 0.1f });
                var requested = today.AddDays(-random.Int(25, 400));
                await AddScreening(person, "Child abuse registry check", requested,
                    status == "pending" ? null : requested.AddDays(random.Int(1, 20)), status, null);
            }
            var referenceCount = random.WeightedRandom(new[] { 0, 1, 2, 3 }, new[] { 0.1f, 0.2f, 0.5f, 0.2f });
            for (var i = 0; i < referenceCount; i++)
            {
                var received = today.AddDays(-random.Int(30, 1200));
                await Exec("""
                    INSERT INTO mcm.person_reference (person_id, referee_name, relationship, contact, received_on, checked_on, notes)
                    VALUES (@person, @name, @relationship, @contact, @received::date, @checked::date, NULL)
                    """, new
                {
                    person,
                    name = faker.Name.FullName(),
                    relationship = random.ArrayElement(new[] { "Former supervisor", "Coworker", "Neighbor", "Faith community leader", "Teacher" }),
                    contact = $"{faker.Internet.UserName().ToLowerInvariant()}@example.org",
                    received = Day(received),
                    @checked = random.Bool(0.8f) ? Day(received.AddDays(random.Int(1, 14))) : null,
                });
                references++;
            }
        }
        return (screenings, references);

        async Task AddScreening(Guid person, string type, DateTime? requested, DateTime? completed, string status, DateTime? expires)
        {
            await Exec("""
                INSERT INTO mcm.person_screening (person_id, screening_type_id, provider, requested_on, completed_on, status,
                                                  expires_on, expiry_reason)
                VALUES (@person, @type, @provider, @requested::date, @completed::date, @status, @expires::date, @reason)
                """, new
            {
                person,
                type = types[type],
                provider = "Synthetic Screening Service",
                requested = Day(requested),
                completed = Day(completed),
                status,
                expires = Day(expires),
                reason = expires is null ? null : "The provider's stated validity.",
            });
            screenings++;
        }

        static string? Day(DateTime? d) => d?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        Task Exec(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
    }
}
