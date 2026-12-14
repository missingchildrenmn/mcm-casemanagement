using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic tags on cases (CASE-15), so the tag picker's most-used order and the tag history
/// have something to show, and an approved closure request for each closed case (CASE-7).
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
