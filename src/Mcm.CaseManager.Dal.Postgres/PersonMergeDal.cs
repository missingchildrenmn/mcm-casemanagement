using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Merging two person records (PER-6). Directors only; the work is mcm.merge_people.</summary>
public sealed class PersonMergeDal(DbSessionFactory sessions) : IPersonMergeDal
{
    /// <summary>Who may merge these two: a Director who sees both records in full, neither their own.</summary>
    private const string MayMergeSql = """
        mcm.user_has_role(@userId, 'director')
        AND (SELECT bool_and(p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id))
               FROM mcm.person p WHERE p.id IN (@a, @b)) IS TRUE
        AND (SELECT count(*) FROM mcm.person WHERE id IN (@a, @b)) = 2
        AND NOT EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.id = @userId AND u.person_id IN (@a, @b))
        """;

    public async Task<MergePreviewData?> PreviewAsync(Guid personA, Guid personB, CancellationToken ct = default)
    {
        if (personA == personB)
            return null;
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {MayMergeSql}", new { a = personA, b = personB, userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = (await s.Connection.QueryAsync<PersonRow>(s.Command("""
            SELECT p.id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   p.birth_date AS "BirthDate", p.birth_year AS "BirthYear",
                   ARRAY(SELECT a.name FROM mcm.person_alias a WHERE a.person_id = p.id ORDER BY a.name) AS "OtherNames",
                   (SELECT count(*) FROM mcm.contact_method c WHERE c.person_id = p.id)::int AS "ContactMethods",
                   ARRAY(SELECT DISTINCT c.number FROM mcm.case_participant cp JOIN mcm.case_file c ON c.id = cp.case_id
                          WHERE cp.person_id = p.id ORDER BY c.number) AS "Cases",
                   (SELECT count(*) FROM mcm.inquiry i WHERE i.caller_person_id = p.id)::int
                   + (SELECT count(*) FROM mcm.inquiry_help_request h WHERE h.subject_person_id = p.id)::int AS "Inquiries",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.person_id = p.id)::int AS "Files",
                   EXISTS (SELECT 1 FROM mcm.app_user u WHERE u.person_id = p.id) AS "HasUser",
                   mcm.is_team_person(p.id) AS "IsTeamPerson"
              FROM mcm.person p WHERE p.id IN (@a, @b)
            """, new { a = personA, b = personB }, ct))).ToDictionary(r => r.Id);
        var candidate = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command("""
            SELECT id FROM mcm.match_candidate
             WHERE least(person_a, person_b) = least(@a, @b) AND greatest(person_a, person_b) = greatest(@a, @b)
            """, new { a = personA, b = personB }, ct));
        await s.CommitAsync(ct);
        return new MergePreviewData(rows[personA].ToData(), rows[personB].ToData(), candidate);
    }

    public async Task<Guid> MergeAsync(Guid keptId, Guid mergedId, string reason, Guid? candidateId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reason);
        reason = reason.Trim();
        if (reason.Length == 0)
            throw new ChangeRefusedException("Give the reason these records are the same person.");
        if (reason.Length > 2000)
            throw new ChangeRefusedException("The reason is too long.");
        if (keptId == mergedId)
            throw new ChangeRefusedException("Choose two different records.");
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {MayMergeSql}", new { a = keptId, b = mergedId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("One of the records doesn't exist, was already merged, or you can't merge it.");
        try
        {
            var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "SELECT mcm.merge_people(@keptId, @mergedId, @reason, @candidateId, @userId)",
                new { keptId, mergedId, reason, candidateId, userId = s.UserId }, ct));
            await s.CommitAsync(ct);
            return id;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.NoDataFound)
        {
            throw new ChangeRefusedException(ex.MessageText);
        }
    }

    public async Task<Guid?> MergedIntoAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var kept = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command("""
            SELECT k.id FROM mcm.person m JOIN mcm.person k ON k.id = m.merged_into
             WHERE m.id = @personId AND k.merged_into IS NULL AND mcm.can_see_person(@userId, k.id)
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return kept;
    }

    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
        public string[]? OtherNames { get; set; }
        public int ContactMethods { get; set; }
        public string[]? Cases { get; set; }
        public int Inquiries { get; set; }
        public int Files { get; set; }
        public bool HasUser { get; set; }
        public bool IsTeamPerson { get; set; }

        public MergePersonData ToData() => new(Id, Name, BirthDate, BirthYear, OtherNames ?? [], ContactMethods, Cases ?? [],
            Inquiries, Files, HasUser, IsTeamPerson);
    }
}
