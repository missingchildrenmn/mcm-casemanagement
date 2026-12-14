using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The Directors' possible-connections review (LINK-3, LINK-6) over the pairs the match check
/// (mcm.check_person_matches, LINK-2) records. Directors only; a Director never sees a pair that
/// involves their own person record.
/// </summary>
public sealed class MatchDal(DbSessionFactory sessions, IRelatedCaseDal related) : IMatchDal
{
    public async Task<IReadOnlyList<MatchCandidateData>> ListAsync(bool decided, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var pairs = (await s.Connection.QueryAsync<PairRow>(s.Command("""
            SELECT m.id AS "Id", m.person_a AS "PersonA", m.person_b AS "PersonB", m.matched_on AS "MatchedOn",
                   m.name_similarity AS "NameSimilarity", m.first_found_at AS "FirstFoundAt", m.last_found_at AS "LastFoundAt",
                   m.status AS "Status", d.display_name AS "DecidedByName", m.decided_at AS "DecidedAt", m.note AS "Note"
              FROM mcm.match_candidate m
              LEFT JOIN mcm.app_user d ON d.id = m.decided_by
             WHERE (m.status = 'open') = NOT @decided
               -- A waiting pair already on one case or inquiry together is that record's team's to see.
               AND (@decided OR NOT mcm.people_share_record(m.person_a, m.person_b))
               AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id IN (m.person_a, m.person_b))
               -- An open pair whose person was merged away is no longer a question.
               AND (@decided OR NOT EXISTS (SELECT 1 FROM mcm.person p WHERE p.id IN (m.person_a, m.person_b) AND p.merged_into IS NOT NULL))
             ORDER BY coalesce(m.decided_at, m.last_found_at) DESC, m.id DESC
             LIMIT @limit
            """, new { decided, userId = s.UserId, limit = MatchLimits.List }, ct))).ToList();
        Guid[] personIds = [.. pairs.SelectMany(p => new[] { p.PersonA, p.PersonB }).Distinct()];
        var people = (await s.Connection.QueryAsync<PersonRow>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   p.birth_date AS "BirthDate", p.birth_year AS "BirthYear", p.merged_into IS NOT NULL AS "Merged",
                   p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id) AS "CanSee", mcm.is_team_person(p.id) AS "IsTeamPerson",
                   p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id)
                   AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id = p.id) AS "CanMerge"
              FROM mcm.person p WHERE p.id = ANY(@personIds)
            """, new { personIds, userId = s.UserId }, ct))).ToDictionary(p => p.Id);
        var cases = (await s.Connection.QueryAsync<CaseRow>(s.Command("""
            SELECT cp.person_id AS "PersonId", c.id AS "CaseId", c.number AS "Number", c.status <> 'closed' AS "IsOpen",
                   cc.name AS "Category",
                   (SELECT string_agg(u.display_name, ', ' ORDER BY u.display_name)
                      FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL) AS "Lead",
                   cp.role AS "Role", mcm.can_see_case(@userId, c.id) AS "CanSee"
              FROM mcm.case_participant cp
              JOIN mcm.case_file c ON c.id = cp.case_id
              LEFT JOIN mcm.case_category cc ON cc.id = c.current_category_id
             WHERE cp.person_id = ANY(@personIds)
             ORDER BY c.number
            """, new { personIds, userId = s.UserId }, ct))).ToLookup(c => c.PersonId);
        await s.CommitAsync(ct);

        MatchPersonData Person(Guid id)
        {
            var p = people[id];
            return new MatchPersonData(p.Id, p.Name, p.BirthDate, p.BirthYear, p.Merged, p.CanSee, p.IsTeamPerson, p.CanMerge,
                [.. cases[id].Select(c => new MatchCaseData(c.CaseId, c.Number, c.IsOpen, c.Category, c.Lead, c.Role, c.CanSee))]);
        }

        return [.. pairs.Select(p => new MatchCandidateData(p.Id, Person(p.PersonA), Person(p.PersonB), p.MatchedOn ?? [], p.NameSimilarity,
            Utc(p.FirstFoundAt), Utc(p.LastFoundAt), p.Status, p.DecidedByName, p.DecidedAt is { } at ? Utc(at) : null, p.Note))];
    }

    public async Task DecideAsync(Guid candidateId, string decision, string? note, CancellationToken ct = default)
    {
        if (decision is not (MatchDecisions.SamePerson or MatchDecisions.NotSame))
            throw new ChangeRefusedException("Choose same person or not the same person.");
        note = Clean(note);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        await DecideRowAsync(s, candidateId, decision, note, ct);
        await s.CommitAsync(ct);
    }

    public async Task DecideRelatedAsync(Guid candidateId, Guid caseId, Guid otherCaseId, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ChangeRefusedException("Give the reason the cases are related.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        // One case of each person.
        var otherNumber = await s.Connection.QuerySingleOrDefaultAsync<string?>(s.Command("""
            SELECT o.number
              FROM mcm.match_candidate m
              JOIN mcm.case_participant x ON x.case_id = @caseId AND x.person_id IN (m.person_a, m.person_b)
              JOIN mcm.case_participant y ON y.case_id = @otherCaseId
                                         AND y.person_id IN (m.person_a, m.person_b) AND y.person_id <> x.person_id
              JOIN mcm.case_file o ON o.id = @otherCaseId
             WHERE m.id = @candidateId
             LIMIT 1
            """, new { candidateId, caseId, otherCaseId }, ct))
            ?? throw new ChangeRefusedException("Choose one case of each person.");
        // Cases already linked (from a case page) need no second link.
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.related_case
                                WHERE case_a = least(@caseId, @otherCaseId) AND case_b = greatest(@caseId, @otherCaseId)
                                  AND unlinked_at IS NULL)
                """, new { caseId, otherCaseId }, ct)))
            await related.LinkAsync(caseId, otherNumber, reason, ct);
        await DecideRowAsync(s, candidateId, MatchDecisions.RelatedCases, Clean(reason), ct);
        await s.CommitAsync(ct);
    }

    public async Task<int> CheckAllAsync(CancellationToken ct = default)
    {
        Guid[] people;
        await using (var s = await sessions.BeginAsync(ct))
        {
            people = [.. await s.Connection.QueryAsync<Guid>(s.Command("SELECT id FROM mcm.person WHERE merged_into IS NULL ORDER BY id", null, ct))];
            await s.CommitAsync(ct);
        }
        // One person per transaction: short locks, and one slow check can't time out the rest.
        var raised = 0;
        foreach (var person in people)
        {
            ct.ThrowIfCancellationRequested();
            await using var s = await sessions.BeginAsync(ct);
            raised += await s.Connection.ExecuteScalarAsync<int>(s.Command("SELECT mcm.check_person_matches(@person)", new { person }, ct));
            await s.CommitAsync(ct);
        }
        return raised;
    }

    private static async Task DecideRowAsync(DbSession s, Guid candidateId, string decision, string? note, CancellationToken ct)
    {
        var changed = await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.match_candidate m
               SET status = @decision, decided_by = @userId, decided_at = now(), note = @note
             WHERE m.id = @candidateId AND m.status = 'open'
               AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id IN (m.person_a, m.person_b))
            """, new { candidateId, decision, note, userId = s.UserId }, ct));
        if (changed == 0)
            throw new RecordNotFoundException("That possible connection isn't open any more.");
    }

    private static string? Clean(string? note)
    {
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        return note?.Length > 2000 ? throw new ChangeRefusedException("The note is too long.") : note;
    }

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors review possible connections (LINK-3).");
    }

    private static DateTimeOffset Utc(DateTime at) => new(DateTime.SpecifyKind(at, DateTimeKind.Utc));

    private sealed class PairRow
    {
        public Guid Id { get; set; }
        public Guid PersonA { get; set; }
        public Guid PersonB { get; set; }
        public string[]? MatchedOn { get; set; }
        public float NameSimilarity { get; set; }
        public DateTime FirstFoundAt { get; set; }
        public DateTime LastFoundAt { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? DecidedByName { get; set; }
        public DateTime? DecidedAt { get; set; }
        public string? Note { get; set; }
    }

    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public bool Merged { get; set; }
        public bool CanSee { get; set; }
        public bool IsTeamPerson { get; set; }
        public bool CanMerge { get; set; }
    }

    private sealed class CaseRow
    {
        public Guid PersonId { get; set; }
        public Guid CaseId { get; set; }
        public string Number { get; set; } = string.Empty;
        public bool IsOpen { get; set; }
        public string? Category { get; set; }
        public string? Lead { get; set; }
        public string Role { get; set; } = string.Empty;
        public bool CanSee { get; set; }
    }
}
