using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic activities on cases (ACT-1): a couple on each case, by its lead, some with a team
/// member interpreting (ACT-4).
/// </summary>
internal static class SyntheticCaseActivities
{
    private static readonly string[] Narratives =
    [
        "Synthetic: called the family for an update; nothing new since last week.",
        "Synthetic: met the parent at the MCM office to go over the search plan.",
        "Synthetic: checked in with the detective on the case; the report is still open.",
        "Synthetic: reviewed new posts on the shared page and noted two leads to follow up.",
    ];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var cases = (await connection.QueryAsync<(Guid Id, DateTime Opened, Guid? Lead)>(new CommandDefinition("""
            SELECT c.id, c.opened_at,
                   (SELECT a.user_id FROM mcm.case_assignment a WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL LIMIT 1)
              FROM mcm.case_file c ORDER BY c.opened_at
            """, transaction: tx, cancellationToken: ct))).ToList();
        var types = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.activity_type WHERE NOT retired AND consent_service_id IS NULL AND code IS NULL ORDER BY sort_order",
            transaction: tx, cancellationToken: ct))).ToList();
        var interpreters = (await connection.QueryAsync<(Guid Person, Guid Language)>(new CommandDefinition("""
            SELECT pl.person_id, pl.language_id FROM mcm.person_language pl
              JOIN mcm.person p ON p.id = pl.person_id AND p.merged_into IS NULL
              JOIN mcm.language l ON l.id = pl.language_id AND NOT l.retired
             WHERE pl.can_interpret AND mcm.is_team_person(pl.person_id) ORDER BY pl.person_id, pl.language_id
            """, transaction: tx, cancellationToken: ct))).ToList();
        if (cases.Count == 0 || types.Count == 0)
            return 0;

        var count = 0;
        for (var i = 0; i < cases.Count; i++)
        {
            var (caseId, opened, lead) = cases[i];
            for (var j = 0; j < 2; j++)
            {
                var interpreted = interpreters.Count > 0 && (i + j) % 3 == 0;
                var (person, language) = interpreted ? interpreters[(i + j) % interpreters.Count] : (Guid.Empty, Guid.Empty);
                var at = DateTime.SpecifyKind(opened, DateTimeKind.Utc).AddDays(1 + j * random.Int(2, 6)).AddHours(random.Int(0, 6));
                // Never in the future, and never before the case was opened.
                var openedUtc = DateTime.SpecifyKind(opened, DateTimeKind.Utc);
                if (at > DateTime.UtcNow)
                    at = new DateTime(Math.Max(openedUtc.AddMinutes(1 + j).Ticks, DateTime.UtcNow.AddHours(-2 + j).Ticks), DateTimeKind.Utc);
                if (at > DateTime.UtcNow)
                    continue;
                count += await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.activity (case_id, type_id, occurred_at, duration_minutes, narrative, recorded_by,
                                              interpreter_used, interpreter_language_id, interpreter_person_id)
                    VALUES (@caseId, @type, @at, @minutes, @narrative, @lead,
                            @interpreted, @language, @person)
                    """, new
                {
                    caseId,
                    type = types[(i + j) % types.Count],
                    at,
                    minutes = random.Int(10, 60),
                    narrative = random.ArrayElement(Narratives),
                    lead,
                    interpreted,
                    language = interpreted ? language : (Guid?)null,
                    person = interpreted ? person : (Guid?)null,
                }, tx, cancellationToken: ct));
            }
        }
        return count;
    }
}
