using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The limited case lookup (CASE-11). Reads only case number, status, subject names, the lead
/// and other assigned case workers, and tip contacts' names, organizations, titles and work
/// contact details. A case whose subject is protected (TEAM-8) and that the user can't see
/// comes back hidden.
/// </summary>
public sealed class CaseLookupDal(DbSessionFactory sessions) : ICaseLookupDal
{
    private const string NameSql = "nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), '')";

    public async Task<IReadOnlyList<CaseLookupData>> LookupAsync(string? name, string? reference, int limit, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // Only those who work with records may look cases up (the business layer checks the role too).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'intake')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the intake team, case workers and Directors can look cases up.");

        // Each way of matching gives a rank and a score; a case's best match wins. Names match
        // as in person search (PER-4): similar spellings, word order, the start of a word.
        var matches = (await s.Connection.QueryAsync<MatchRow>(s.Command($"""
            WITH q AS (
                SELECT mcm.search_text(coalesce(@name, '')) AS t,
                       lower(regexp_replace(coalesce(@reference, ''), '[\s-]', '', 'g')) AS r
            ),
            subjects AS (
                SELECT cp.case_id, cp.person_id FROM mcm.case_participant cp WHERE cp.role = 'subject'
            ),
            hits AS (
                SELECT e.case_id, 0 AS rank, 1.0::float8 AS score, 'police case number' AS matched_on
                  FROM mcm.external_reference e, q
                 WHERE e.kind = 'law_enforcement' AND q.r <> '' AND e.match_key = q.r
                UNION ALL
                SELECT c.id, 1, 1.0, 'case number'
                  FROM mcm.case_file c, q
                 WHERE q.r <> '' AND lower(regexp_replace(c.number, '[\s-]', '', 'g')) = q.r
                UNION ALL
                SELECT x.case_id, 2,
                       greatest(mcm.name_similarity(q.t, p.given_name || ' ' || p.family_name),
                                public.word_similarity(q.t, mcm.search_text(p.given_name || ' ' || p.family_name)),
                                CASE WHEN length(q.t) >= 3
                                      AND (' ' || mcm.search_text(p.given_name || ' ' || p.family_name)) LIKE '% ' || replace(replace(replace(q.t, '\', '\\'), '%', '\%'), '_', '\_') || '%'
                                     THEN 0.9 END),
                       'subject name'
                  FROM subjects x JOIN mcm.person p ON p.id = x.person_id, q
                 WHERE q.t <> ''
                UNION ALL
                SELECT x.case_id, 3,
                       greatest(mcm.name_similarity(q.t, a.name),
                                public.word_similarity(q.t, mcm.search_text(a.name)),
                                CASE WHEN length(q.t) >= 3
                                      AND (' ' || mcm.search_text(a.name)) LIKE '% ' || replace(replace(replace(q.t, '\', '\\'), '%', '\%'), '_', '\_') || '%'
                                     THEN 0.9 END),
                       'other name'
                  FROM subjects x JOIN mcm.person_alias a ON a.person_id = x.person_id, q
                 WHERE q.t <> ''
            ),
            best AS (
                SELECT DISTINCT ON (case_id) case_id, rank, score, matched_on
                  FROM hits
                 WHERE score >= @threshold
                 -- A subject's own name and their other names count alike: the better match wins.
                 ORDER BY case_id, least(rank, 2), score DESC, rank
            )
            SELECT c.id AS "Id", c.number AS "Number", c.status AS "Status", b.matched_on AS "MatchedOn",
                   mcm.can_see_case(@userId, c.id) AS "CanSee",
                   EXISTS (SELECT 1 FROM subjects x WHERE x.case_id = c.id AND mcm.is_team_person(x.person_id)) AS "Protected",
                   (SELECT u.display_name FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL LIMIT 1) AS "LeadName",
                   (SELECT array_agg(u.display_name ORDER BY u.display_name) FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = c.id AND NOT a.is_lead AND a.ended_at IS NULL) AS "OtherWorkers",
                   -- PER-8: a flagged subject is marked wherever the name is shown.
                   (SELECT array_agg({NameSql} || CASE WHEN mcm.shows_do_not_disclose(@userId, p.id) THEN ' (do not disclose)' ELSE '' END
                                     ORDER BY p.family_name, p.given_name)
                      FROM subjects x JOIN mcm.person p ON p.id = x.person_id
                     WHERE x.case_id = c.id) AS "SubjectNames"
              FROM best b JOIN mcm.case_file c ON c.id = b.case_id
             -- A case matched by name: the better the name, the higher (CASE ... DESC); then the latest case.
             ORDER BY CASE WHEN b.rank < 2 THEN b.rank ELSE 2 END, b.score DESC, c.opened_at DESC
             LIMIT @limit
            """, new { userId = s.UserId, name, reference, limit, threshold = PersonDal.DuplicateNameThreshold }, ct))).ToList();

        var shown = matches.Where(m => m.CanSee || !m.Protected).Select(m => m.Id).ToArray();
        var contacts = shown.Length == 0 ? [] : (await s.Connection.QueryAsync<ContactRow>(s.Command($"""
            -- One entry per tip contact, with all their current organization connections.
            SELECT cp.case_id AS "CaseId",
                   min({NameSql}) || CASE WHEN mcm.shows_do_not_disclose(@userId, cp.person_id) THEN ' (do not disclose)' ELSE '' END AS "Name",
                   -- Each connection's title with its own organization.
                   string_agg(DISTINCT concat_ws(', ', nullif(o.title, ''), g.name), '; ') FILTER (WHERE o.id IS NOT NULL) AS "Organization",
                   (SELECT array_agg(m.value ORDER BY m.kind DESC, m.value) FROM mcm.contact_method m
                     JOIN mcm.person_organization w ON w.id = m.person_organization_id
                     WHERE m.person_id = cp.person_id AND m.is_current AND m.safety <> 'unsafe' AND m.kind IN ('phone', 'email')
                       -- PER-8: not for a flagged contact; the lookup is where details are passed on to callers.
                       AND NOT mcm.shows_do_not_disclose(@userId, cp.person_id)
                       AND (w.from_on IS NULL OR w.from_on <= mcm.local_today()) AND (w.to_on IS NULL OR w.to_on >= mcm.local_today())) AS "WorkContacts"
              FROM mcm.case_participant cp
              JOIN mcm.person p ON p.id = cp.person_id
              LEFT JOIN mcm.person_organization o ON o.person_id = p.id
                    AND (o.from_on IS NULL OR o.from_on <= mcm.local_today()) AND (o.to_on IS NULL OR o.to_on >= mcm.local_today())
              LEFT JOIN mcm.organization g ON g.id = o.organization_id
             WHERE cp.case_id = ANY(@shown) AND cp.is_tip_contact
               AND (cp.from_on IS NULL OR cp.from_on <= mcm.local_today()) AND (cp.to_on IS NULL OR cp.to_on >= mcm.local_today())
             GROUP BY cp.case_id, cp.person_id
             ORDER BY min(p.family_name), min(p.given_name)
            """, new { shown, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);

        return [.. matches.Select(m => m.Protected && !m.CanSee
            // Not even what matched: that would say a protected person is a case's subject.
            ? new CaseLookupData(m.Id, true, null, null, string.Empty, [], null, [], [], false)
            : new CaseLookupData(m.Id, false, m.Number, m.Status, m.MatchedOn, m.SubjectNames ?? [], m.LeadName, m.OtherWorkers ?? [],
                [.. contacts.Where(c => c.CaseId == m.Id).Select(c => new TipContactData(c.Name ?? "(no name)", c.Organization, c.WorkContacts ?? []))],
                m.CanSee))];
    }

    private sealed class MatchRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string MatchedOn { get; set; } = string.Empty;
        public bool CanSee { get; set; }
        public bool Protected { get; set; }
        public string? LeadName { get; set; }
        public string[]? OtherWorkers { get; set; }
        public string[]? SubjectNames { get; set; }
    }

    private sealed class ContactRow
    {
        public Guid CaseId { get; set; }
        public string? Name { get; set; }
        public string? Organization { get; set; }
        public string[]? WorkContacts { get; set; }
    }
}
