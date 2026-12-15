using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic relationships between people (PER-7) and do-not-disclose flags (PER-8): each case's
/// parent or guardian is the subject's parent, some subjects of different cases are siblings
/// (so the relationships cross cases, as they do in real life), and a few subjects have a friend
/// who isn't on any case. One parent is marked do-not-disclose. Notes are generic and invented.
/// </summary>
internal static class SyntheticRelationships
{
    public static async Task<(int Relationships, int DoNotDisclose)> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var random = new Randomizer(seed);
        var pairs = (await connection.QueryAsync<(Guid Subject, Guid Parent)>(new CommandDefinition("""
            SELECT s.person_id, p.person_id
              FROM mcm.case_file c
              JOIN mcm.case_participant s ON s.case_id = c.id AND s.role = 'subject'
              JOIN mcm.case_participant p ON p.case_id = c.id AND p.role = 'parent_guardian'
             ORDER BY c.opened_at, c.id
            """, transaction: tx, cancellationToken: ct))).ToList();
        if (pairs.Count == 0)
            return (0, 0);
        // People on no case and not on MCM's team: the subjects' friends.
        var others = (await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT p.id FROM mcm.person p
             WHERE p.merged_into IS NULL AND NOT mcm.is_team_person(p.id)
               AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.person_id = p.id)
               AND NOT EXISTS (SELECT 1 FROM mcm.case_participant cp WHERE cp.person_id = p.id)
               AND NOT EXISTS (SELECT 1 FROM mcm.person_organization m WHERE m.person_id = p.id)
             ORDER BY p.id
            """, transaction: tx, cancellationToken: ct))).ToList();

        var count = 0;
        for (var i = 0; i < pairs.Count; i++)
        {
            var (subject, parent) = pairs[i];
            if (subject == parent)
                continue;
            count += await Add(parent, subject, "parent", i % 3 == 0 ? "Synthetic: lives with the child most of the week." : null);
            // Every third subject is the sibling of the next case's subject.
            if (i % 3 == 1 && i + 1 < pairs.Count && pairs[i + 1].Subject != subject && pairs[i + 1].Subject != parent
                && pairs[i + 1].Parent != subject)
                count += await Add(subject, pairs[i + 1].Subject, "sibling", "Synthetic: half-siblings, raised in different homes.");
            if (i % 4 == 2 && others.Count > 0)
                count += await Add(subject, others[random.Int(0, others.Count - 1)], "friend", "Synthetic: classmate the family mentioned.");
        }

        // PER-8: one parent asked that their whereabouts not be shared.
        var flagged = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE mcm.person SET do_not_disclose = true,
                   do_not_disclose_reason = 'Synthetic: asked that their address not be given to the other parent.'
             WHERE id = @parent AND NOT do_not_disclose
            """, new { parent = pairs[Math.Min(2, pairs.Count - 1)].Parent }, tx, cancellationToken: ct));
        return (count, flagged);

        Task<int> Add(Guid a, Guid b, string kind, string? notes) => connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO mcm.person_relationship (person_a_id, person_b_id, kind, notes)
            VALUES (@a, @b, @kind, @notes)
            ON CONFLICT DO NOTHING
            """, new { a, b, kind, notes }, tx, cancellationToken: ct));
    }
}
