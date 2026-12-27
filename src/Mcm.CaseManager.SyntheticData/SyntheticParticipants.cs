using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic case participants (CASE-4), missing-person profiles (CASE-5) and external
/// references (CASE-6): each case gets a subject and a parent or guardian from the synthetic
/// people who aren't on MCM's team, and most get an invented police report number.
/// </summary>
internal static class SyntheticParticipants
{
    private static readonly string[] Builds = ["slim", "medium", "heavy", "athletic"];
    private static readonly string[] Hair = ["brown, shoulder length", "black, short", "blond, long", "red, curly"];
    private static readonly string[] Eyes = ["brown", "blue", "green", "hazel"];
    private static readonly string[] Places = ["Example Park, north entrance", "a bus stop on Sample Avenue", "the school parking lot", "a friend's apartment building"];

    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var cases = (await connection.QueryAsync<(Guid Id, DateTime Opened)>(new CommandDefinition(
            "SELECT id, opened_at FROM mcm.case_file ORDER BY opened_at", transaction: tx, cancellationToken: ct))).ToList();
        var people = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT p.id FROM mcm.person p
             WHERE p.merged_into IS NULL AND NOT mcm.is_team_person(p.id)
               AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.person_id = p.id)
             ORDER BY p.id
            """, transaction: tx, cancellationToken: ct))).ToList();
        if (cases.Count == 0 || people.Count < 2)
            return 0;

        var count = 0;
        for (var i = 0; i < cases.Count; i++)
        {
            var (caseId, opened) = cases[i];
            var subject = people[(2 * i) % people.Count];
            var parent = people[(2 * i + 1) % people.Count];
            count += await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO mcm.case_participant (case_id, person_id, role, is_tip_contact)
                VALUES (@caseId, @subject, 'subject', false), (@caseId, @parent, 'parent_guardian', false)
                ON CONFLICT DO NOTHING
                """, new { caseId, subject, parent }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO mcm.missing_person_profile (case_id, person_id, height, build, hair, eyes, last_seen_at, last_seen_location, circumstances,
                                                         clothing, school, photo_available)
                VALUES (@caseId, @subject, @height, @build, @hair, @eyes, @lastSeen, @place, 'Synthetic: left after an argument at home.',
                        'Gray hooded sweatshirt and jeans.', 'Example High School', 'yes')
                ON CONFLICT (case_id, person_id) DO NOTHING
                """, new
            {
                caseId,
                subject,
                height = $"{random.Int(4, 6)} ft {random.Int(0, 11)} in",
                build = random.ArrayElement(Builds),
                hair = random.ArrayElement(Hair),
                eyes = random.ArrayElement(Eyes),
                lastSeen = DateTime.SpecifyKind(opened, DateTimeKind.Utc).AddDays(-random.Int(1, 5)),
                place = random.ArrayElement(Places),
            }, tx, cancellationToken: ct));
            if (i % 4 != 3)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.external_reference (case_id, kind, agency, reference_number)
                    VALUES (@caseId, 'law_enforcement', 'Example County Sheriff', @number)
                    """, new { caseId, number = $"SYN-{random.Int(10, 99)}-{random.Int(10000, 99999)}" }, tx, cancellationToken: ct));
            }
        }
        return count;
    }
}
