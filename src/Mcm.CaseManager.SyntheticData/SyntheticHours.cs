using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic volunteer hours (VOL-1, VOL-3, VOL-5): each team member logs a handful of entries
/// over the past year (case work against one of their own cases), and some one month as a
/// period. Entered by the member's own user when they have one, otherwise by the Director.
/// </summary>
internal static class SyntheticHours
{
    private static readonly string[] Notes =
    [
        "Phone shifts.",
        "Flyer drop on the east side.",
        "Search briefing and follow-up calls.",
        "Volunteer meeting.",
        "Updated the case notes.",
    ];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var types = (await connection.QueryAsync<(Guid Id, string Name)>(new CommandDefinition(
            "SELECT id, name FROM mcm.time_type WHERE NOT retired ORDER BY sort_order", transaction: tx, cancellationToken: ct))).ToList();
        var members = (await connection.QueryAsync<(Guid Person, Guid? User)>(new CommandDefinition("""
            SELECT p.id, (SELECT u.id FROM mcm.app_user u WHERE u.person_id = p.id LIMIT 1)
              FROM mcm.person p
             WHERE p.merged_into IS NULL AND mcm.is_team_person(p.id)
             ORDER BY p.id
            """, transaction: tx, cancellationToken: ct))).ToList();
        var director = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT u.id FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = 'director'
             ORDER BY u.id LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        // Case work names only a case the member is (or was) assigned to: the database checks it.
        var assigned = (await connection.QueryAsync<(Guid Person, Guid Case)>(new CommandDefinition("""
            SELECT DISTINCT u.person_id, a.case_id FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id
             WHERE u.person_id IS NOT NULL ORDER BY 1, 2
            """, transaction: tx, cancellationToken: ct))).ToLookup(x => x.Person, x => x.Case);
        if (types.Count == 0 || members.Count == 0)
            return 0;
        var caseWork = types.FirstOrDefault(t => t.Name == "Case work").Id;
        // A month in one entry is general work, never case work without its case.
        var lumpType = types.FirstOrDefault(t => t.Id != caseWork).Id;

        var today = DateTime.UtcNow.Date;
        var count = 0;
        foreach (var (person, user) in members)
        {
            // Entered by the member, or by the Director for a member without an account.
            if ((user ?? director) is not { } enteredBy)
                continue;
            var cases = assigned[person].ToList();
            // Case work only for members with a case of their own.
            var choices = (cases.Count > 0 ? types : types.Where(t => t.Id != caseWork)).ToArray();
            for (var i = random.Int(4, 9); i > 0; i--)
            {
                var type = random.ArrayElement(choices);
                var onCase = type.Id == caseWork && cases.Count > 0;
                count += await Insert(person, today.AddDays(-random.Int(1, 330)), null, random.Int(1, 12) / 2m, type.Id,
                    onCase ? cases[random.Int(0, cases.Count - 1)] : null, random.Bool(0.5f) ? random.ArrayElement(Notes) : null, enteredBy);
            }
            // One month entered at once (VOL-3: a period, for those who log in lumps).
            if (lumpType != Guid.Empty && random.Bool(0.5f))
            {
                var month = new DateTime(today.Year, today.Month, 1).AddMonths(-random.Int(2, 6));
                count += await Insert(person, month, month.AddMonths(1).AddDays(-1), random.Int(8, 30), lumpType, null,
                    "Hours for the month.", enteredBy);
            }
        }
        return count;

        Task<int> Insert(Guid person, DateTime worked, DateTime? periodEnd, decimal hours, Guid type, Guid? caseId, string? note, Guid enteredBy)
            => connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO mcm.time_entry (person_id, worked_on, period_end, hours, time_type_id, case_id, note, entered_by)
                VALUES (@person, @worked::date, @periodEnd::date, @hours, @type, @caseId, @note, @enteredBy)
                """, new { person, worked = Day(worked), periodEnd = Day(periodEnd), hours, type, caseId, note, enteredBy }, tx, cancellationToken: ct));

        static string? Day(DateTime? d) => d?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}
