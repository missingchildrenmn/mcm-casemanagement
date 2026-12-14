using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class TeamDal(DbSessionFactory sessions) : ITeamDal
{
    /// <summary>A Director, and not about themselves (TEAM-3, TEAM-11).</summary>
    private const string CanEditSql = """
        mcm.user_has_role(@userId, 'director')
        AND @personId IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
        """;

    public async Task<TeamDetailsData?> GetDetailsAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.can_see_person(@userId, @personId) AND EXISTS (SELECT 1 FROM mcm.person WHERE id = @personId AND merged_into IS NULL)",
                args, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var affiliations = await s.Connection.QueryAsync<AffiliationRow>(s.Command("""
            SELECT a.id AS "Id", a.affiliation_type_id AS "AffiliationTypeId", t.name AS "TypeName", t.is_team AS "IsTeamType",
                   a.started_on AS "StartedOn", a.ended_on AS "EndedOn", a.notes AS "Notes"
              FROM mcm.person_affiliation a
              JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id
             WHERE a.person_id = @personId
             ORDER BY a.ended_on IS NOT NULL, a.started_on DESC NULLS LAST, t.sort_order
            """, args, ct));
        var skills = await s.Connection.QueryAsync<PersonSkillData>(s.Command("""
            SELECT ps.id AS "Id", ps.skill_id AS "SkillId", k.name AS "SkillName", k.definition AS "SkillDefinition", ps.note AS "Note"
              FROM mcm.person_skill ps
              JOIN mcm.skill k ON k.id = ps.skill_id
             WHERE ps.person_id = @personId
             ORDER BY k.sort_order, k.name
            """, args, ct));
        var isTeam = await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.is_team_person(@personId)", args, ct));
        await s.CommitAsync(ct);
        return new TeamDetailsData(personId, isTeam,
            [.. affiliations.Select(a => new AffiliationData(a.Id, a.AffiliationTypeId, a.TypeName, a.IsTeamType,
                TaskDal.Date(a.StartedOn), TaskDal.Date(a.EndedOn), a.Notes))],
            [.. skills]);
    }

    public async Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", new { userId = s.UserId, personId }, ct)))
            throw new ChangeRefusedException("Only a Director can change someone's team details, and not their own.");
        await s.CommitAsync(ct);
    }

    public Task<Guid> InsertAffiliationAsync(Guid personId, AffiliationData affiliation, CancellationToken ct = default)
        => InsertAsync(personId, """
            INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on, ended_on, notes)
            SELECT @personId, @AffiliationTypeId, @StartedOn::date, @EndedOn::date, @Notes
            """, AffiliationArgs(affiliation), ct);

    public Task UpdateAffiliationAsync(Guid personId, AffiliationData affiliation, CancellationToken ct = default)
        => ChangeAsync(personId, """
            UPDATE mcm.person_affiliation
               SET affiliation_type_id = @AffiliationTypeId, started_on = @StartedOn::date, ended_on = @EndedOn::date, notes = @Notes
             WHERE id = @Id AND person_id = @personId
            """, AffiliationArgs(affiliation), ct, keepsProtection: true);

    public Task DeleteAffiliationAsync(Guid personId, Guid id, CancellationToken ct = default)
        => ChangeAsync(personId, "DELETE FROM mcm.person_affiliation WHERE id = @Id AND person_id = @personId",
            new Dictionary<string, object?> { ["Id"] = id }, ct, keepsProtection: true);

    public Task<Guid> InsertSkillAsync(Guid personId, PersonSkillData skill, CancellationToken ct = default)
        => InsertAsync(personId, """
            INSERT INTO mcm.person_skill (person_id, skill_id, note)
            SELECT @personId, @SkillId, @Note
            """, new Dictionary<string, object?> { ["SkillId"] = skill.SkillId, ["Note"] = skill.Note }, ct);

    public Task UpdateSkillAsync(Guid personId, PersonSkillData skill, CancellationToken ct = default)
        // Only the note changes: a different skill is a new row, so two rows can't swap skills
        // part-way through a save and trip the one-row-per-skill rule.
        => ChangeAsync(personId, "UPDATE mcm.person_skill SET note = @Note WHERE id = @Id AND person_id = @personId",
            new Dictionary<string, object?> { ["Id"] = skill.Id, ["Note"] = skill.Note }, ct);

    public Task DeleteSkillAsync(Guid personId, Guid id, CancellationToken ct = default)
        => ChangeAsync(personId, "DELETE FROM mcm.person_skill WHERE id = @Id AND person_id = @personId",
            new Dictionary<string, object?> { ["Id"] = id }, ct);

    private async Task<Guid> InsertAsync(Guid personId, string insertSql, Dictionary<string, object?> values, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = Args(s, personId, values);
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid?>(s.Command(
            $"{insertSql} WHERE {CanEditSql} RETURNING id", args, ct)));
        if (id is null)
            throw new ChangeRefusedException("Only a Director can change someone's team details, and not their own.");
        await s.CommitAsync(ct);
        return id.Value;
    }

    /// <param name="keepsProtection">
    /// Refuse the change if it leaves a person who was protected with no team position: a former
    /// team member stays protected (TEAM-12), so a team position is ended, never taken away.
    /// </param>
    private async Task ChangeAsync(Guid personId, string changeSql, Dictionary<string, object?> values, CancellationToken ct,
        bool keepsProtection = false)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = Args(s, personId, values);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
            throw new ChangeRefusedException("Only a Director can change someone's team details, and not their own.");
        var wasTeam = keepsProtection && await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.is_team_person(@personId)", args, ct));
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command(changeSql, args, ct)));
        if (count != 1)
            throw new ConcurrencyException("Someone else changed these positions or skills after you opened them. Reload to see their change, then make yours again.");
        if (wasTeam && !await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.is_team_person(@personId)", args, ct)))
            throw new ChangeRefusedException(
                "This would remove the person's only team position, and with it the protection of their history. Set an end date instead.");
        await s.CommitAsync(ct);
    }

    private static DynamicParameters Args(DbSession s, Guid personId, Dictionary<string, object?> values)
    {
        var args = new DynamicParameters(values);
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        return args;
    }

    private static Dictionary<string, object?> AffiliationArgs(AffiliationData a) => new()
    {
        ["Id"] = a.Id,
        ["AffiliationTypeId"] = a.AffiliationTypeId,
        ["StartedOn"] = a.StartedOn?.ToDateTime(TimeOnly.MinValue),
        ["EndedOn"] = a.EndedOn?.ToDateTime(TimeOnly.MinValue),
        ["Notes"] = a.Notes,
    };

    private static async Task<T> RefusalsAsync<T>(Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException("This person already has that skill.");
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.CheckViolation)
        {
            throw new ChangeRefusedException("An affiliation can't end before it starts.");
        }
    }

    public async Task<IReadOnlyList<TeamMemberData>> ListDirectoryAsync(TeamDirectoryCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        await using var s = await sessions.BeginAsync(ct);
        // Everyone who uses the app may search the directory (TEAM-3). It reads only directory
        // details and never joins to inquiries, cases or anything about a person as a client.
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM mcm.app_user u JOIN mcm.app_user_role r ON r.user_id = u.id
                                WHERE u.id = @userId AND u.status = 'active')
                """, new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("You can't see the team directory.");
        var rows = await s.Connection.QueryAsync<TeamMemberData>(s.Command($"""
            WITH current_team AS (
                SELECT a.person_id, t.name, t.sort_order
                  FROM mcm.person_affiliation a
                  JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id
                 WHERE t.is_team
                   AND (a.started_on IS NULL OR a.started_on <= @today)
                   AND (a.ended_on IS NULL OR a.ended_on >= @today)
            ),
            -- Only the newest record of each training counts, as in the compliance report, and
            -- only while it hasn't expired; retired trainings aren't shown.
            latest_training AS ({TrainingDal.LatestSql}),
            current_training AS (
                SELECT l.person_id, l.training_type_id
                  FROM latest_training l JOIN mcm.training_type t ON t.id = l.training_type_id AND NOT t.retired
                 WHERE l.expires_on IS NULL OR l.expires_on >= @today
            )
            SELECT p.id AS "PersonId", concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) AS "Name",
                   (SELECT string_agg(DISTINCT c.name, ', ') FROM current_team c WHERE c.person_id = p.id) AS "Positions",
                   (SELECT string_agg(l.name || CASE WHEN pl.can_interpret THEN ' (interprets)' ELSE '' END, ', ' ORDER BY pl.is_primary DESC, l.name)
                      FROM mcm.person_language pl JOIN mcm.language l ON l.id = pl.language_id WHERE pl.person_id = p.id) AS "Languages",
                   (SELECT string_agg(k.name, ', ' ORDER BY k.sort_order, k.name)
                      FROM mcm.person_skill ps JOIN mcm.skill k ON k.id = ps.skill_id WHERE ps.person_id = p.id) AS "Skills",
                   (SELECT string_agg(cm.value, ', ' ORDER BY cm.is_preferred DESC, cm.created_at)
                      FROM mcm.contact_method cm
                     WHERE cm.person_id = p.id AND cm.is_current AND cm.safety <> 'unsafe' AND cm.kind IN ('phone', 'email')) AS "Contacts",
                   (SELECT string_agg(t.name, ', ' ORDER BY t.sort_order, t.name)
                      FROM current_training ct JOIN mcm.training_type t ON t.id = ct.training_type_id
                     WHERE ct.person_id = p.id) AS "Trainings",
                   mcm.shows_do_not_disclose(@userId, p.id) AS "DoNotDisclose"
              FROM mcm.person p
             WHERE p.merged_into IS NULL
               AND EXISTS (SELECT 1 FROM current_team c WHERE c.person_id = p.id)
               AND (@language::uuid IS NULL OR EXISTS (
                        SELECT 1 FROM mcm.person_language pl
                         WHERE pl.person_id = p.id AND pl.language_id = @language AND (NOT @interpreters OR pl.can_interpret)))
               AND (@skill::uuid IS NULL OR EXISTS (SELECT 1 FROM mcm.person_skill ps WHERE ps.person_id = p.id AND ps.skill_id = @skill))
               AND (@training::uuid IS NULL OR EXISTS (
                        SELECT 1 FROM current_training ct WHERE ct.person_id = p.id AND ct.training_type_id = @training))
               AND (@name::text IS NULL OR mcm.search_text(p.given_name || ' ' || p.family_name) LIKE '%' || replace(replace(replace(mcm.search_text(@name), '\', '\\'), '%', '\%'), '_', '\_') || '%')
             ORDER BY p.family_name, p.given_name
            """, new
        {
            language = criteria.LanguageId,
            interpreters = criteria.InterpretersOnly,
            skill = criteria.SkillId,
            training = criteria.TrainingTypeId,
            name = string.IsNullOrWhiteSpace(criteria.Name) ? null : criteria.Name.Trim(),
            // "Current" is judged by the date in Minnesota, as everywhere else.
            today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue),
            userId = s.UserId,
        }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<LookupData>> ListAffiliationTypesAsync(CancellationToken ct = default)
        => await ListAsync("SELECT id AS \"Id\", name AS \"Name\", NULL::text AS \"Code\" FROM mcm.affiliation_type WHERE NOT retired ORDER BY sort_order, name", ct);

    public async Task<IReadOnlyList<LookupData>> ListSkillsAsync(CancellationToken ct = default)
        => await ListAsync("SELECT id AS \"Id\", name AS \"Name\", NULL::text AS \"Code\" FROM mcm.skill WHERE NOT retired ORDER BY sort_order, name", ct);

    private async Task<IReadOnlyList<LookupData>> ListAsync(string sql, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command(sql, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private sealed class AffiliationRow
    {
        public Guid Id { get; set; }
        public Guid AffiliationTypeId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public bool IsTeamType { get; set; }
        public DateTime? StartedOn { get; set; }
        public DateTime? EndedOn { get; set; }
        public string? Notes { get; set; }
    }
}
