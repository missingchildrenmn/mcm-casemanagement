using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Synthetic previously encountered persons (PEP-1 to PEP-5, PEP-11 to PEP-14): a case worker asks for a
/// designation, a Director designates the parent of one case, who then turns up on another case
/// (so the database's own triggers link the file and send the alerts), with outside records, a
/// note, a summary and a highlight. A second designation is closed, so the closed list isn't
/// empty. Every record is invented.
/// </summary>
internal static class SyntheticPeps
{
    public static async Task<int> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        // One row per case (its first subject and parent), whatever else is on it.
        var cases = (await connection.QueryAsync<CaseRow>(new CommandDefinition("""
            SELECT * FROM (
                SELECT DISTINCT ON (c.id) c.id AS CaseId, c.opened_at AS Opened,
                       s.person_id AS Subject, p.id AS ParentRow, p.person_id AS Parent,
                       (SELECT a.user_id FROM mcm.case_assignment a WHERE a.case_id = c.id AND a.is_lead LIMIT 1) AS Lead
                  FROM mcm.case_file c
                  JOIN mcm.case_participant s ON s.case_id = c.id AND s.role = 'subject'
                  JOIN mcm.case_participant p ON p.case_id = c.id AND p.role = 'parent_guardian'
                 ORDER BY c.id, s.created_at, p.created_at) x
             ORDER BY Opened, CaseId
            """, transaction: tx, cancellationToken: ct))).ToList();
        var director = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition("""
            SELECT u.id FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = 'director'
             ORDER BY u.id LIMIT 1
            """, transaction: tx, cancellationToken: ct));
        if (cases.Count < 3 || director is null)
            return 0;

        // The parent of the second case: asked for by the case's lead, designated by a Director.
        var first = cases[1];
        var pep = first.Parent;
        // A later case they aren't on yet, where they turn up again; and someone else for a closed
        // designation. (Synthetic people can repeat across cases when there are few of them.)
        var onCase = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT DISTINCT case_id FROM mcm.case_participant WHERE person_id = @pep", new { pep }, tx, cancellationToken: ct))).ToHashSet();
        var later = cases.Skip(2).Where(c => !onCase.Contains(c.CaseId)).ToList();
        var turnUp = later.FirstOrDefault(c => c.Opened > first.Opened.AddDays(9)) ?? later.FirstOrDefault();
        var closed = cases.FirstOrDefault(c => c.CaseId != first.CaseId && c.Subject != pep);
        if (first.Lead is { } lead)
        {
            await Exec("""
                INSERT INTO mcm.pep_request (person_id, case_id, note, requested_by, requested_at)
                VALUES (@pep, @caseId, 'Synthetic: the same parent was named in an older case; please consider a designation.', @lead, least(@at, now()))
                """, new { pep, caseId = first.CaseId, lead, at = first.Opened.AddDays(7) });
            // As the app does: the request is an alert to the Directors (never to the person themself).
            await Exec("""
                INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
                SELECT u.id, 'pep_request', 'person', @pep
                  FROM mcm.app_user u
                  JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = 'director'
                 WHERE u.status = 'active' AND u.person_id IS DISTINCT FROM @pep
                """, new { pep });
        }
        await Exec("""
            INSERT INTO mcm.pep (person_id, reason, designated_by, designated_at)
            VALUES (@pep, 'Synthetic: took the child out of state twice without the other parent''s consent.', @director, least(@at, now()))
            """, new { pep, director, at = first.Opened.AddDays(9) });
        var count = 1;

        // PEP-5: they turn up on a later case; the triggers link the file and alert the case team.
        if (turnUp is not null)
        {
            await Exec("""
                INSERT INTO mcm.case_participant (case_id, person_id, role, is_tip_contact)
                VALUES (@caseId, @pep, 'relative', false)
                """, new { caseId = turnUp.CaseId, pep });
        }

        // PEP-3, PEP-4, PEP-14: outside records, one shared and one for the Directors only.
        var record = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO mcm.pep_record (person_id, kind, record_date, jurisdiction, record_number, description,
                                        matched_on, match_confidence, source, visibility, recorded_by)
            VALUES (@pep, 'missing_incident', @on::date, 'Example County', 'SYN-MI-1042',
                    'Synthetic: child reported missing for three days; found with this parent in another state.',
                    ARRAY['name', 'date_of_birth'], 'likely', 'news_report', 'shared', @director)
            RETURNING id
            """, new { pep, on = Day(first.Opened.AddYears(-3)), director }, tx, cancellationToken: ct));
        await Exec("""
            INSERT INTO mcm.pep_record_person (pep_record_id, person_id, role) VALUES (@record, @child, 'the child')
            """, new { record, child = first.Subject });
        await Exec("""
            INSERT INTO mcm.pep_record (person_id, kind, record_date, jurisdiction, description, legal_status,
                                        matched_on, match_confidence, source, visibility, recorded_by)
            VALUES (@pep, 'allegation', @on::date, 'Sample County',
                    'Synthetic: allegation of interfering with custody; no charge recorded.', 'alleged',
                    ARRAY['name', 'address'], 'possible', 'law_enforcement', 'directors', @director)
            """, new { pep, on = Day(first.Opened.AddYears(-2)), director });

        // PEP-12, PEP-13: the Directors' own note, summary and a highlighted item.
        await Exec("""
            INSERT INTO mcm.pep_note (person_id, title, body, visibility, written_by)
            VALUES (@pep, 'Called the office twice', 'Synthetic: asked whether the other parent had been in touch. Gave no new information.', 'directors', @director)
            """, new { pep, director });
        await Exec("""
            INSERT INTO mcm.pep_summary (person_id, summary, visibility)
            VALUES (@pep, 'Synthetic summary: two earlier incidents of taking the child out of state; now appears on a second case as a relative.', 'directors')
            """, new { pep });
        await Exec("""
            INSERT INTO mcm.pep_highlight (person_id, item_kind, item_id, comment, marked_by)
            VALUES (@pep, 'case_participant', @row, 'Synthetic: the case where this started.', @director)
            """, new { pep, row = first.ParentRow, director });

        // A second designation, closed after a review.
        if (closed is null)
            return count;
        await Exec("""
            INSERT INTO mcm.pep (person_id, reason, designated_by, designated_at, closed_by, closed_at, close_reason)
            VALUES (@person, 'Synthetic: ran away repeatedly with the same adult.', @director, least(@designated, now()), @director, least(@closed, now()),
                    'Synthetic: no further concerns after the review.')
            """, new { person = closed.Subject, director, designated = closed.Opened.AddDays(3), closed = closed.Opened.AddDays(60) });
        count++;
        return count;

        Task Exec(string sql, object args) => connection.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));

        static string Day(DateTime d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class CaseRow
    {
        public Guid CaseId { get; init; }
        public DateTime Opened { get; init; }
        public Guid Subject { get; init; }
        public Guid ParentRow { get; init; }
        public Guid Parent { get; init; }
        public Guid? Lead { get; init; }
    }
}
