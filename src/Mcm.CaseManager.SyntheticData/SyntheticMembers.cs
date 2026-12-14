using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic incidents and reprimands (TEAM-26) and milestones (TEAM-29), so the member timeline
/// (TEAM-28) has something of each kind. Descriptions are generic and invented.
/// </summary>
internal static class SyntheticMembers
{
    private static readonly string[] Descriptions =
    [
        "Missed two scheduled shifts without telling the coordinator.",
        "Shared a flyer before the family approved its wording.",
        "Arrived late to a search briefing.",
        "Used a personal email address for a case message.",
    ];

    public static async Task<(int Incidents, int Milestones)> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var incidentTypes = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.incident_type", transaction: tx, cancellationToken: ct))).ToDictionary(t => t.Name, t => t.Id);
        var milestoneTypes = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.milestone_type", transaction: tx, cancellationToken: ct))).ToDictionary(t => t.Name, t => t.Id);
        var people = (await connection.QueryAsync<(Guid Id, DateTime? Started)>(new CommandDefinition("""
            SELECT a.person_id, min(a.started_on)::timestamp FROM mcm.person_affiliation a
              JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id AND t.is_team
             GROUP BY a.person_id ORDER BY a.person_id
            """, transaction: tx, cancellationToken: ct))).ToList();
        var today = DateTime.UtcNow.Date;
        int incidents = 0, milestones = 0;
        foreach (var (person, started) in people)
        {
            var since = started ?? today.AddYears(-2);
            if (since > today.AddDays(-30))
                since = today.AddDays(-30);
            await Exec("""
                INSERT INTO mcm.person_milestone (person_id, milestone_type_id, occurred_on, note)
                VALUES (@person, @type, @on::date, NULL)
                """, new { person, type = milestoneTypes["Completed onboarding"], on = Day(since.AddDays(random.Int(5, 25))) });
            milestones++;
            if (random.Bool(0.4f))
            {
                await Exec("""
                    INSERT INTO mcm.person_milestone (person_id, milestone_type_id, occurred_on, note)
                    VALUES (@person, @type, @on::date, @note)
                    """, new { person, type = milestoneTypes["Recognition"], on = Day(Between(since, today.AddDays(-10))), note = "Thanked at the volunteer meeting." });
                milestones++;
            }
            if (random.Bool(0.25f))
            {
                // Not before they joined; resolved (up to 30 days later) by now.
                var occurred = Between(since, today.AddDays(-40));
                var resolved = random.Bool(0.6f);
                await Exec("""
                    INSERT INTO mcm.person_incident (person_id, incident_type_id, occurred_on, description, reported_by, action_taken,
                                                     status, resolved_on, informed_on)
                    VALUES (@person, @type, @occurred::date, @description, 'Coordinator', @action, @status, @resolvedOn::date, @informed::date)
                    """, new
                {
                    person,
                    type = incidentTypes[random.ArrayElement(new[] { "Incident", "Verbal warning", "Written reprimand" })],
                    occurred = Day(occurred),
                    description = random.ArrayElement(Descriptions),
                    action = "Talked it through with the member.",
                    status = resolved ? "resolved" : "open",
                    resolvedOn = resolved ? Day(occurred.AddDays(random.Int(3, 30))) : null,
                    informed = Day(occurred.AddDays(2)),
                });
                incidents++;
            }
        }
        return (incidents, milestones);

        DateTime Between(DateTime from, DateTime to) => to <= from ? from : from.AddDays(random.Int(0, (int)(to - from).TotalDays));

        static string? Day(DateTime? d) => d?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        Task Exec(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
    }
}
