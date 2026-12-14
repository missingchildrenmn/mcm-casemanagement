using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class ScreeningDal(DbSessionFactory sessions) : IScreeningDal
{
    /// <summary>A Director, and not about themselves (TEAM-18, TEAM-11).</summary>
    private const string CanEditSql = """
        mcm.user_has_role(@userId, 'director')
        AND @personId IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
        AND mcm.is_team_person(@personId)
        """;

    private const string Refusal = "Only a Director can change someone's screenings and references, and not their own.";

    private const string Stale = "Someone else changed these screenings or references after you opened them. Reload to see their change, then make yours again.";

    private const string DefaultExpectedReferences = "2";

    /// <summary>
    /// The screening of each type that counts: the most recent by completion date (or, if not
    /// done yet, request date, or else the day it was entered), so a screening still in
    /// progress counts over an older one.
    /// </summary>
    private const string LatestSql = $"""
        SELECT DISTINCT ON (ps.person_id, ps.screening_type_id) ps.*
          FROM mcm.person_screening ps
         ORDER BY ps.person_id, ps.screening_type_id, {RecencySql}
        """;

    /// <summary>Newest first, for a screening (alias ps).</summary>
    private const string RecencySql = "coalesce(ps.completed_on, ps.requested_on, ps.created_at::date) DESC, ps.created_at DESC, ps.id DESC";

    /// <summary>People who hold a team position today.</summary>
    private const string TeamTodaySql = """
        SELECT DISTINCT a.person_id
          FROM mcm.person_affiliation a
          JOIN mcm.affiliation_type t ON t.id = a.affiliation_type_id AND t.is_team
          JOIN mcm.person p ON p.id = a.person_id AND p.merged_into IS NULL
         WHERE (a.started_on IS NULL OR a.started_on <= mcm.local_today())
           AND (a.ended_on IS NULL OR a.ended_on >= mcm.local_today())
        """;

    public async Task<ScreeningRecordsData?> GetForPersonAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        // Directors only (TEAM-18, TEAM-22); a Director's own are for the other Directors (TEAM-11).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var screenings = await s.Connection.QueryAsync<ScreeningRow>(s.Command($"""
            SELECT ps.id AS "Id", ps.screening_type_id AS "ScreeningTypeId", t.name AS "TypeName", ps.provider AS "Provider",
                   ps.requested_on AS "RequestedOn", ps.completed_on AS "CompletedOn", ps.status AS "Status",
                   ps.expires_on AS "ExpiresOn", ps.expiry_reason AS "ExpiryReason", ps.notes AS "Notes",
                   CASE WHEN row_number() OVER (PARTITION BY ps.screening_type_id ORDER BY {RecencySql}) > 1
                        THEN 'replaced' ELSE mcm.screening_standing(ps.status, ps.expires_on) END AS "Standing",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'screening' AND l.team_record_id = ps.id)::int AS "FileCount",
                   ps.xmin::text::bigint AS "Version", t.validity_months AS "ValidityMonths"
              FROM mcm.person_screening ps
              JOIN mcm.screening_type t ON t.id = ps.screening_type_id
             WHERE ps.person_id = @personId
             ORDER BY t.sort_order, t.name, {RecencySql}
            """, args, ct));
        var references = await s.Connection.QueryAsync<ReferenceRow>(s.Command("""
            SELECT r.id AS "Id", r.referee_name AS "RefereeName", r.relationship AS "Relationship", r.contact AS "Contact",
                   r.received_on AS "ReceivedOn", r.checked_on AS "CheckedOn", u.display_name AS "CheckedByName",
                   r.notes AS "Notes",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'reference' AND l.team_record_id = r.id)::int AS "FileCount",
                   r.xmin::text::bigint AS "Version"
              FROM mcm.person_reference r
              LEFT JOIN mcm.app_user u ON u.id = r.checked_by
             WHERE r.person_id = @personId
             ORDER BY r.received_on DESC NULLS FIRST, r.created_at DESC
            """, args, ct));
        var expected = await ExpectedReferencesAsync(s, ct);
        await s.CommitAsync(ct);
        return new ScreeningRecordsData([.. screenings.Select(r => r.ToData())], [.. references.Select(r => r.ToData())], expected);
    }

    public async Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", new { userId = s.UserId, personId }, ct)))
            throw new ChangeRefusedException(Refusal);
        await s.CommitAsync(ct);
    }

    public async Task<Guid> InsertScreeningAsync(Guid personId, PersonScreeningData screening, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(screening);
        await using var s = await sessions.BeginAsync(ct);
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid?>(s.Command($"""
            INSERT INTO mcm.person_screening (person_id, screening_type_id, provider, requested_on, completed_on, status,
                                              expires_on, expiry_reason, notes)
            SELECT @personId, @ScreeningTypeId, @Provider, @RequestedOn::date, @CompletedOn::date, @Status,
                   @ExpiresOn::date, @ExpiryReason, @Notes
             WHERE {CanEditSql}
            RETURNING id
            """, ScreeningArgs(s, personId, screening), ct)));
        if (id is null)
            throw new ChangeRefusedException(Refusal);
        await s.CommitAsync(ct);
        return id.Value;
    }

    public async Task UpdateScreeningAsync(Guid personId, PersonScreeningData screening, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(screening);
        await using var s = await sessions.BeginAsync(ct);
        var args = ScreeningArgs(s, personId, screening);
        await EnsureCanEditAsync(s, args, ct);
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.person_screening
               SET screening_type_id = @ScreeningTypeId, provider = @Provider, requested_on = @RequestedOn::date,
                   completed_on = @CompletedOn::date, status = @Status, expires_on = @ExpiresOn::date,
                   expiry_reason = @ExpiryReason, notes = @Notes
             WHERE id = @Id AND person_id = @personId AND xmin::text::bigint = @Version
            """, args, ct)));
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    public Task DeleteScreeningAsync(Guid personId, Guid id, long version, CancellationToken ct = default)
        => DeleteAsync("mcm.person_screening", personId, id, version, ct);

    public async Task<Guid> InsertReferenceAsync(Guid personId, PersonReferenceData reference, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await using var s = await sessions.BeginAsync(ct);
        // Whoever records the check date is recorded as having checked it.
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid?>(s.Command($"""
            INSERT INTO mcm.person_reference (person_id, referee_name, relationship, contact, received_on, checked_on,
                                              checked_by, notes)
            SELECT @personId, @RefereeName, @Relationship, @Contact, @ReceivedOn::date, @CheckedOn::date,
                   CASE WHEN @CheckedOn::date IS NOT NULL THEN @userId END, @Notes
             WHERE {CanEditSql}
            RETURNING id
            """, ReferenceArgs(s, personId, reference), ct)));
        if (id is null)
            throw new ChangeRefusedException(Refusal);
        await s.CommitAsync(ct);
        return id.Value;
    }

    public async Task UpdateReferenceAsync(Guid personId, PersonReferenceData reference, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await using var s = await sessions.BeginAsync(ct);
        var args = ReferenceArgs(s, personId, reference);
        await EnsureCanEditAsync(s, args, ct);
        // The checker stays who first recorded the check, unless the check date is cleared.
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.person_reference
               SET referee_name = @RefereeName, relationship = @Relationship, contact = @Contact,
                   received_on = @ReceivedOn::date, checked_on = @CheckedOn::date,
                   checked_by = CASE WHEN @CheckedOn::date IS NULL THEN NULL ELSE coalesce(checked_by, @userId) END,
                   notes = @Notes
             WHERE id = @Id AND person_id = @personId AND xmin::text::bigint = @Version
            """, args, ct)));
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    public Task DeleteReferenceAsync(Guid personId, Guid id, long version, CancellationToken ct = default)
        => DeleteAsync("mcm.person_reference", personId, id, version, ct);

    public async Task<IReadOnlyList<ScreeningTypeData>> ListTypesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<ScreeningTypeData>(s.Command("""
            SELECT id AS "Id", name AS "Name", definition AS "Definition", validity_months AS "ValidityMonths",
                   required AS "Required"
              FROM mcm.screening_type WHERE NOT retired ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<ScreeningOverviewData> GetOverviewAsync(ScreeningOverviewCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var expected = await ExpectedReferencesAsync(s, ct);
        // For each team member: their latest screening of each type they have had, plus each
        // required type they haven't (missing); someone with no screening at all gets one
        // "missing" row. A Director's own row is left out (TEAM-11).
        var rows = await s.Connection.QueryAsync<OverviewRow>(s.Command($"""
            WITH team AS ({TeamTodaySql}),
            latest AS ({LatestSql}),
            items AS (
                SELECT l.person_id, l.screening_type_id, mcm.screening_standing(l.status, l.expires_on) AS standing,
                       l.completed_on, l.expires_on
                  FROM latest l
                  JOIN team t ON t.person_id = l.person_id
                  JOIN mcm.screening_type st ON st.id = l.screening_type_id AND NOT st.retired
                UNION ALL
                SELECT t.person_id, st.id, 'missing', NULL::date, NULL::date
                  FROM team t
                  JOIN mcm.screening_type st ON st.required AND NOT st.retired
                 WHERE NOT EXISTS (SELECT 1 FROM latest l WHERE l.person_id = t.person_id AND l.screening_type_id = st.id)
            ),
            rows AS (
                SELECT i.* FROM items i
                UNION ALL
                SELECT t.person_id, NULL::uuid, 'missing', NULL::date, NULL::date
                  FROM team t
                 WHERE NOT EXISTS (SELECT 1 FROM items i WHERE i.person_id = t.person_id)
            ),
            refs AS (
                SELECT t.person_id, (SELECT count(*) FROM mcm.person_reference r WHERE r.person_id = t.person_id)::int AS n
                  FROM team t
            ),
            people AS (
                SELECT r.person_id,
                       bool_or(r.standing NOT IN ('current')) OR max(f.n) < @expected AS needs_attention
                  FROM rows r JOIN refs f ON f.person_id = r.person_id
                 GROUP BY r.person_id
            )
            SELECT x.person_id AS "PersonId", concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) AS "PersonName",
                   x.screening_type_id AS "ScreeningTypeId", st.name AS "TypeName", x.standing AS "Standing",
                   x.completed_on AS "CompletedOn", x.expires_on AS "ExpiresOn", f.n AS "ReferenceCount",
                   pp.needs_attention AS "PersonNeedsAttention"
              FROM rows x
              JOIN people pp ON pp.person_id = x.person_id
              JOIN refs f ON f.person_id = x.person_id
              JOIN mcm.person p ON p.id = x.person_id
              LEFT JOIN mcm.screening_type st ON st.id = x.screening_type_id
             WHERE x.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
               AND (@standing::text IS NULL OR x.standing = @standing)
               AND (@attention::boolean IS NULL OR pp.needs_attention = @attention)
               AND (@name::text IS NULL OR mcm.search_text(p.given_name || ' ' || p.family_name)
                        LIKE '%' || replace(replace(replace(mcm.search_text(@name), '\', '\\'), '%', '\%'), '_', '\_') || '%')
             ORDER BY p.family_name, p.given_name, x.person_id, st.sort_order NULLS FIRST, st.name
            """, new
        {
            userId = s.UserId,
            expected,
            standing = criteria.Standing is null ? null : ScreeningStanding.All.Contains(criteria.Standing) ? criteria.Standing
                : throw new ArgumentException("There is no such standing.", nameof(criteria)),
            attention = criteria.NeedsAttention,
            name = string.IsNullOrWhiteSpace(criteria.Name) ? null : criteria.Name.Trim(),
        }, ct));
        await s.CommitAsync(ct);
        return new ScreeningOverviewData([.. rows.Select(r => new ScreeningOverviewRowData(r.PersonId, r.PersonName,
            r.ScreeningTypeId, r.TypeName, r.Standing, TaskDal.Date(r.CompletedOn), TaskDal.Date(r.ExpiresOn),
            r.ReferenceCount, r.PersonNeedsAttention))], expected);
    }

    public async Task<IReadOnlyList<ExpiringTrainingData>> ListExpiringAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // Directors only (TEAM-20); a Director's own screenings are for the other Directors.
        var rows = await s.Connection.QueryAsync<(Guid PersonId, string PersonName, string TypeName, DateTime ExpiresOn, string Standing)>(s.Command($"""
            WITH team AS ({TeamTodaySql}), latest AS ({LatestSql})
            SELECT l.person_id, concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), t.name, l.expires_on,
                   mcm.screening_standing(l.status, l.expires_on)
              FROM latest l
              JOIN team tm ON tm.person_id = l.person_id
              JOIN mcm.screening_type t ON t.id = l.screening_type_id AND NOT t.retired
              JOIN mcm.person p ON p.id = l.person_id
             WHERE l.expires_on IS NOT NULL AND l.status = 'cleared'
               AND mcm.screening_standing(l.status, l.expires_on) IN ('expiring', 'expired')
               AND mcm.user_has_role(@userId, 'director')
               AND l.person_id IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
             ORDER BY mcm.screening_standing(l.status, l.expires_on) = 'expired',
                      CASE WHEN l.expires_on < mcm.local_today() THEN mcm.local_today() - l.expires_on
                           ELSE l.expires_on - mcm.local_today() END,
                      p.family_name, p.given_name
             LIMIT 200
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new ExpiringTrainingData(r.PersonId, r.PersonName, r.TypeName, DateOnly.FromDateTime(r.ExpiresOn), r.Standing, "screening"))];
    }

    public async Task<IReadOnlyList<OwnScreeningData>?> GetOwnStandingAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var personId = await s.Connection.ExecuteScalarAsync<Guid?>(s.Command(
            "SELECT person_id FROM mcm.app_user WHERE id = @userId AND status = 'active'", new { userId = s.UserId }, ct));
        if (personId is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        // Only current or due: no dates, results or statuses (TEAM-18); and only for someone who
        // holds a team position today, as in the overview.
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                $"SELECT EXISTS (SELECT 1 FROM ({TeamTodaySql}) t WHERE t.person_id = @personId)", new { personId }, ct)))
        {
            await s.CommitAsync(ct);
            return [];
        }
        var rows = await s.Connection.QueryAsync<(string Name, string Standing)>(s.Command($"""
            WITH latest AS ({LatestSql})
            SELECT t.name, mcm.screening_standing(l.status, l.expires_on)
              FROM latest l JOIN mcm.screening_type t ON t.id = l.screening_type_id AND NOT t.retired
             WHERE l.person_id = @personId
            UNION ALL
            SELECT t.name, 'missing'
              FROM mcm.screening_type t
             WHERE t.required AND NOT t.retired
               AND NOT EXISTS (SELECT 1 FROM mcm.person_screening ps WHERE ps.person_id = @personId AND ps.screening_type_id = t.id)
            UNION ALL
            -- With nothing recorded and no type required, one general "due", as on the overview.
            SELECT 'Screening', 'missing'
             WHERE NOT EXISTS (SELECT 1 FROM mcm.person_screening ps WHERE ps.person_id = @personId)
               AND NOT EXISTS (SELECT 1 FROM mcm.screening_type t WHERE t.required AND NOT t.retired)
            ORDER BY 1
            """, new { personId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new OwnScreeningData(r.Name, ScreeningStanding.IsCurrent(r.Standing)))];
    }

    private async Task DeleteAsync(string table, Guid personId, Guid id, long version, CancellationToken ct)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new DynamicParameters(new { userId = s.UserId, personId, id, version });
        await EnsureCanEditAsync(s, args, ct);
        int count;
        try
        {
            count = await s.Connection.ExecuteAsync(s.Command(
                $"DELETE FROM {table} WHERE id = @id AND person_id = @personId AND xmin::text::bigint = @version", args, ct));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.RestrictViolation)
        {
            throw new ChangeRefusedException("This has a file attached, so it is kept. Correct it instead.");
        }
        if (count != 1)
            throw new ConcurrencyException(Stale);
        await s.CommitAsync(ct);
    }

    private static async Task EnsureCanEditAsync(DbSession s, object args, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
            throw new ChangeRefusedException(Refusal);
    }

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors can see this.");
    }

    internal static async Task<int> ExpectedReferencesAsync(DbSession s, CancellationToken ct)
    {
        var value = await s.Connection.ExecuteScalarAsync<string?>(s.Command(
            "SELECT value FROM mcm.setting WHERE name = 'expected_references'", null, ct));
        return int.TryParse(value ?? DefaultExpectedReferences, out var n) && n >= 0 ? n : 2;
    }

    private static DynamicParameters ScreeningArgs(DbSession s, Guid personId, PersonScreeningData x)
    {
        var args = new DynamicParameters();
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        args.Add("Id", x.Id);
        args.Add("ScreeningTypeId", x.ScreeningTypeId);
        args.Add("Provider", x.Provider);
        args.Add("RequestedOn", x.RequestedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("CompletedOn", x.CompletedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("Status", ScreeningStatus.All.Contains(x.Status) ? x.Status
            : throw new ChangeRefusedException("Choose a status."));
        args.Add("ExpiresOn", x.ExpiresOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("ExpiryReason", x.ExpiryReason);
        args.Add("Notes", x.Notes);
        args.Add("Version", x.Version);
        return args;
    }

    private static DynamicParameters ReferenceArgs(DbSession s, Guid personId, PersonReferenceData x)
    {
        var args = new DynamicParameters();
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        args.Add("Id", x.Id);
        args.Add("RefereeName", x.RefereeName);
        args.Add("Relationship", x.Relationship);
        args.Add("Contact", x.Contact);
        args.Add("ReceivedOn", x.ReceivedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("CheckedOn", x.CheckedOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("Notes", x.Notes);
        args.Add("Version", x.Version);
        return args;
    }

    private static async Task<T> RefusalsAsync<T>(Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            throw new ChangeRefusedException("Check the dates: a screening can't be completed before it was requested, or expire before it was completed; a referee needs a name.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new ChangeRefusedException("That screening type isn't on the list.");
        }
    }

    private sealed class ScreeningRow
    {
        public Guid Id { get; set; }
        public Guid ScreeningTypeId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string? Provider { get; set; }
        public DateTime? RequestedOn { get; set; }
        public DateTime? CompletedOn { get; set; }
        public string Status { get; set; } = ScreeningStatus.Pending;
        public DateTime? ExpiresOn { get; set; }
        public string? ExpiryReason { get; set; }
        public string? Notes { get; set; }
        public string Standing { get; set; } = ScreeningStanding.Pending;
        public int FileCount { get; set; }
        public long Version { get; set; }
        public int? ValidityMonths { get; set; }

        public PersonScreeningData ToData() => new(Id, ScreeningTypeId, TypeName, Provider, TaskDal.Date(RequestedOn),
            TaskDal.Date(CompletedOn), Status, TaskDal.Date(ExpiresOn), ExpiryReason, Notes, Standing, FileCount, Version, ValidityMonths);
    }

    private sealed class ReferenceRow
    {
        public Guid Id { get; set; }
        public string RefereeName { get; set; } = string.Empty;
        public string? Relationship { get; set; }
        public string? Contact { get; set; }
        public DateTime? ReceivedOn { get; set; }
        public DateTime? CheckedOn { get; set; }
        public string? CheckedByName { get; set; }
        public string? Notes { get; set; }
        public int FileCount { get; set; }
        public long Version { get; set; }

        public PersonReferenceData ToData() => new(Id, RefereeName, Relationship, Contact, TaskDal.Date(ReceivedOn),
            TaskDal.Date(CheckedOn), CheckedByName, Notes, FileCount, Version);
    }

    private sealed class OverviewRow
    {
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public Guid? ScreeningTypeId { get; set; }
        public string? TypeName { get; set; }
        public string Standing { get; set; } = string.Empty;
        public DateTime? CompletedOn { get; set; }
        public DateTime? ExpiresOn { get; set; }
        public int ReferenceCount { get; set; }
        public bool PersonNeedsAttention { get; set; }
    }
}
