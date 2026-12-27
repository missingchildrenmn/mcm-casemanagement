using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic tags on cases (CASE-15), so the tag picker's most-used order and the tag history
/// have something to show, an approved closure request for each closed case (CASE-7), and a
/// signed consent form on every other open case (PER-9): a parent's for a minor, which counts
/// once its signature is validated and checked (CASE-32), and a conservator's for an adult,
/// which waits for its documents (CASE-20); a flyer where the form counts, and shared public information on some other open cases (CASE-19, CASE-29).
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
                         k AS (INSERT INTO mcm.consent (case_id, subject_person_id, signed_by_person_id, authority, signed_on, notes,
                                                       validation_method, notarized_on, notary_state, notary_county, notary_commission_expires,
                                                       verified_by, verified_at)
                               SELECT @caseId, s.person_id, g.person_id,
                                      CASE WHEN mcm.subject_is_adult(@caseId, s.person_id) THEN 'conservatorship' ELSE 'parent' END,
                                      (SELECT (opened_at AT TIME ZONE 'America/Chicago')::date FROM mcm.case_file WHERE id = @caseId),
                                      'Synthetic consent form.',
                                      -- A minor's is notarized and checked (CASE-32); an adult's still waits for its check.
                                      x.method,
                                      CASE WHEN x.method = 'notary' THEN x.opened END,
                                      CASE WHEN x.method = 'notary' THEN 'Minnesota' END,
                                      CASE WHEN x.method = 'notary' THEN 'Sample County' END,
                                      CASE WHEN x.method = 'notary' THEN x.opened + 700 END,
                                      CASE WHEN x.checked THEN x.checker END,
                                      CASE WHEN x.checked THEN now() END
                                 FROM s, g,
                                      LATERAL (SELECT y.*, y.checker IS NOT NULL AND y.method = 'notary' AS checked
                                                 FROM (SELECT CASE WHEN mcm.subject_is_adult(@caseId, s.person_id) THEN 'selfie_id' ELSE 'notary' END AS method,
                                                              (c.opened_at AT TIME ZONE 'America/Chicago')::date AS opened,
                                                              (SELECT a.user_id FROM mcm.case_assignment a WHERE a.case_id = c.id
                                                                ORDER BY a.is_lead DESC, a.id LIMIT 1) AS checker
                                                         FROM mcm.case_file c WHERE c.id = @caseId) y) x
                                WHERE NOT EXISTS (SELECT 1 FROM mcm.consent WHERE case_id = @caseId)
                               RETURNING id)
                    INSERT INTO mcm.consent_covered_service (consent_id, service_id)
                    SELECT k.id, cs.id FROM k, mcm.consent_service cs WHERE cs.name IN ('Flyers and posters', 'Social media')
                    """, new { caseId }, tx, cancellationToken: ct));
                // A flyer where the form counts (CASE-19, CASE-28).
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.publicity (case_id, type_id, where_ran, started_on, notes)
                    SELECT @caseId, pt.id, 'Synthetic library notice board',
                           (SELECT (opened_at AT TIME ZONE 'America/Chicago')::date FROM mcm.case_file WHERE id = @caseId),
                           'Synthetic flyer.'
                      FROM mcm.publicity_type pt
                     WHERE pt.name = 'Poster or flyer'
                       AND EXISTS (SELECT 1 FROM mcm.consent k WHERE k.case_id = @caseId AND mcm.consent_is_current(k.id))
                       AND NOT EXISTS (SELECT 1 FROM mcm.publicity WHERE case_id = @caseId)
                    """, new { caseId }, tx, cancellationToken: ct));
            }
            else if (status == "open" && i % 3 == 1)
            {
                // Shared public information needs no consent (CASE-29).
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO mcm.publicity (case_id, type_id, where_ran, started_on, source)
                    SELECT @caseId, pt.id, 'Shared on the MCM page',
                           (SELECT (opened_at AT TIME ZONE 'America/Chicago')::date FROM mcm.case_file WHERE id = @caseId),
                           'Synthetic sheriff''s office press release'
                      FROM mcm.publicity_type pt
                     WHERE pt.name = 'Shared public information'
                       AND NOT EXISTS (SELECT 1 FROM mcm.publicity WHERE case_id = @caseId)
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
