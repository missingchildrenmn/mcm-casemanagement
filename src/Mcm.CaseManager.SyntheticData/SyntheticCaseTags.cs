using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic tags on cases (CASE-15), so the tag picker's most-used order and the tag history
/// have something to show, an approved closure request for each closed case (CASE-7), and a
/// signed consent form on every other open case (PER-9): a parent's for a minor, which counts at
/// once, and a conservator's for an adult, which waits for its documents (CASE-20).
/// </summary>
internal static class SyntheticCaseTags
{
    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        var cases = (await connection.QueryAsync<(Guid Id, string Status, Guid Category, DateTime? Closed)>(new CommandDefinition(
            "SELECT id, status, current_category_id, closed_at FROM mcm.case_file ORDER BY opened_at", transaction: tx, cancellationToken: ct))).ToList();
        var tags = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.tag WHERE NOT retired ORDER BY sort_order, name", transaction: tx, cancellationToken: ct))).ToList();
        var count = 0;
        for (var i = 0; i < cases.Count; i++)
        {
            var (caseId, status, category, closed) = cases[i];
            if (tags.Count > 0)
            {
                // Two tags each, the first few tags more often, so "most used" has an order.
                foreach (var tag in new[] { tags[i % Math.Min(3, tags.Count)], tags[(i * 7 + 3) % tags.Count] }.Distinct())
                {
                    count += await connection.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO mcm.case_tag (case_id, tag_id) VALUES (@caseId, @tag) ON CONFLICT DO NOTHING",
                        new { caseId, tag }, tx, cancellationToken: ct));
                }
            }
            if (status == "open" && i % 2 == 0)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    WITH s AS (SELECT cp.person_id FROM mcm.case_participant cp
                                WHERE cp.case_id = @caseId AND cp.role = 'subject' ORDER BY cp.id LIMIT 1),
                         g AS (SELECT cp.person_id FROM mcm.case_participant cp
                                WHERE cp.case_id = @caseId AND cp.role <> 'subject'
                                  AND cp.person_id NOT IN (SELECT person_id FROM s) ORDER BY cp.id LIMIT 1),
                         k AS (INSERT INTO mcm.consent (case_id, subject_person_id, signed_by_person_id, authority, signed_on, notes)
                               SELECT @caseId, s.person_id, g.person_id,
                                      CASE WHEN mcm.subject_is_adult(@caseId, s.person_id) THEN 'conservatorship' ELSE 'parent' END,
                                      (SELECT (opened_at AT TIME ZONE 'America/Chicago')::date FROM mcm.case_file WHERE id = @caseId),
                                      'Synthetic consent form.'
                                 FROM s, g
                                WHERE NOT EXISTS (SELECT 1 FROM mcm.consent WHERE case_id = @caseId)
                               RETURNING id)
                    INSERT INTO mcm.consent_covered_service (consent_id, service_id)
                    SELECT k.id, cs.id FROM k, mcm.consent_service cs WHERE cs.name IN ('Flyers and posters', 'Social media')
                    """, new { caseId }, tx, cancellationToken: ct));
            }
            if (status == "closed")
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.case_closure_request (case_id, requested_at, reason, closing_category_id, decision, decided_at)
                    SELECT @caseId, @closed, 'Located safe (synthetic).', @category, 'approved', @closed
                     WHERE NOT EXISTS (SELECT 1 FROM mcm.case_closure_request WHERE case_id = @caseId)
                    """, new { caseId, closed, category }, tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE mcm.case_file SET closure_reason = 'Located safe (synthetic).' WHERE id = @caseId AND closure_reason IS NULL",
                    new { caseId }, tx, cancellationToken: ct));
            }
        }
        return count;
    }
}
