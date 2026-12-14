using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class TrainingDal(DbSessionFactory sessions) : ITrainingDal
{
    /// <summary>A Director, and not about themselves (TEAM-14, TEAM-11).</summary>
    private const string CanEditSql = """
        mcm.user_has_role(@userId, 'director')
        AND @personId IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
        """;

    private const string Refusal = "Only a Director can change someone's trainings, and not their own.";

    /// <summary>The newest record of each training a person holds (the one that counts): the latest completion.</summary>
    internal const string LatestSql = """
        SELECT DISTINCT ON (pt.person_id, pt.training_type_id) pt.*
          FROM mcm.person_training pt
         ORDER BY pt.person_id, pt.training_type_id, pt.completed_on DESC, pt.created_at DESC, pt.id DESC
        """;

    public async Task<IReadOnlyList<PersonTrainingData>?> GetForPersonAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId };
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT mcm.can_see_training_details(@userId, @personId)
                   AND EXISTS (SELECT 1 FROM mcm.person WHERE id = @personId AND merged_into IS NULL)
                """, args, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<Row>(s.Command("""
            SELECT pt.id AS "Id", pt.training_type_id AS "TrainingTypeId", t.name AS "TypeName", t.kind AS "Kind",
                   pt.completed_on AS "CompletedOn", pt.expires_on AS "ExpiresOn", pt.issuer AS "Issuer",
                   pt.certificate_number AS "CertificateNumber", pt.notes AS "Notes",
                   CASE WHEN row_number() OVER (PARTITION BY pt.training_type_id
                                                ORDER BY pt.completed_on DESC, pt.created_at DESC, pt.id DESC) > 1
                        THEN 'replaced' ELSE mcm.training_status(pt.expires_on) END AS "Status",
                   pt.xmin::text::bigint AS "Version",
                   (SELECT count(*) FROM mcm.document_link l WHERE l.team_kind = 'training' AND l.team_record_id = pt.id)::int AS "FileCount"
              FROM mcm.person_training pt
              JOIN mcm.training_type t ON t.id = pt.training_type_id
             WHERE pt.person_id = @personId
             ORDER BY t.sort_order, t.name, pt.completed_on DESC, pt.created_at DESC
            """, args, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", new { userId = s.UserId, personId }, ct)))
            throw new ChangeRefusedException(Refusal);
        await s.CommitAsync(ct);
    }

    public async Task<Guid> InsertAsync(Guid personId, PersonTrainingData training, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(training);
        await using var s = await sessions.BeginAsync(ct);
        var id = await RefusalsAsync(() => s.Connection.ExecuteScalarAsync<Guid?>(s.Command($"""
            INSERT INTO mcm.person_training (person_id, training_type_id, completed_on, expires_on, issuer, certificate_number, notes)
            SELECT @personId, @TrainingTypeId, @CompletedOn::date, @ExpiresOn::date, @Issuer, @CertificateNumber, @Notes
             WHERE {CanEditSql}
            RETURNING id
            """, Args(s, personId, training), ct)));
        if (id is null)
            throw new ChangeRefusedException(Refusal);
        await s.CommitAsync(ct);
        return id.Value;
    }

    public async Task UpdateAsync(Guid personId, PersonTrainingData training, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(training);
        await using var s = await sessions.BeginAsync(ct);
        var args = Args(s, personId, training);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
            throw new ChangeRefusedException(Refusal);
        var count = await RefusalsAsync(() => s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.person_training
               SET training_type_id = @TrainingTypeId, completed_on = @CompletedOn::date, expires_on = @ExpiresOn::date,
                   issuer = @Issuer, certificate_number = @CertificateNumber, notes = @Notes
             WHERE id = @Id AND person_id = @personId AND xmin::text::bigint = @Version
            """, args, ct)));
        if (count != 1)
            throw new ConcurrencyException("Someone else changed these trainings after you opened them. Reload to see their change, then make yours again.");
        await s.CommitAsync(ct);
    }

    public async Task DeleteAsync(Guid personId, Guid id, long version, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { userId = s.UserId, personId, id, version };
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {CanEditSql}", args, ct)))
            throw new ChangeRefusedException(Refusal);
        int count;
        try
        {
            count = await s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.person_training WHERE id = @id AND person_id = @personId AND xmin::text::bigint = @version", args, ct));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.RestrictViolation)
        {
            throw new ChangeRefusedException("This training has a certificate copy attached, so it is kept. Correct it instead.");
        }
        if (count != 1)
            throw new ConcurrencyException("Someone else changed these trainings after you opened them. Reload to see their change, then make yours again.");
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<TrainingTypeData>> ListTypesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<TrainingTypeData>(s.Command("""
            SELECT id AS "Id", name AS "Name", definition AS "Definition", kind AS "Kind", validity_months AS "ValidityMonths"
              FROM mcm.training_type WHERE NOT retired ORDER BY sort_order, name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<PositionRequirementsData>> ListRequirementsAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        // A retired training no longer counts (and saving the position drops it); a retired
        // position is still listed while it has requirements, so they can be cleared.
        var rows = await s.Connection.QueryAsync<(Guid Id, string Name, bool IsTeam, bool Retired, Guid[]? Trainings)>(s.Command("""
            SELECT a.id, a.name, a.is_team, a.retired,
                   (SELECT array_agg(r.training_type_id ORDER BY t.sort_order, t.name)
                      FROM mcm.position_requirement r JOIN mcm.training_type t ON t.id = r.training_type_id
                     WHERE r.affiliation_type_id = a.id AND NOT t.retired)
              FROM mcm.affiliation_type a
             WHERE NOT a.retired OR EXISTS (SELECT 1 FROM mcm.position_requirement r WHERE r.affiliation_type_id = a.id)
             ORDER BY a.retired, a.sort_order, a.name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new PositionRequirementsData(r.Id, r.Name, r.IsTeam, r.Trainings ?? [], r.Retired))];
    }

    public async Task SetRequirementsAsync(Guid affiliationTypeId, IReadOnlyCollection<Guid> trainingTypeIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trainingTypeIds);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var ids = trainingTypeIds.Distinct().ToArray();
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.affiliation_type WHERE id = @affiliationTypeId)", new { affiliationTypeId }, ct)))
            throw new RecordNotFoundException("That position doesn't exist.");
        // Only what changed is written, so the change log shows exactly what was added or removed.
        await s.Connection.ExecuteAsync(s.Command("""
            DELETE FROM mcm.position_requirement
             WHERE affiliation_type_id = @affiliationTypeId AND NOT (training_type_id = ANY(@ids))
            """, new { affiliationTypeId, ids }, ct));
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.position_requirement (affiliation_type_id, training_type_id)
            SELECT @affiliationTypeId, t.id FROM mcm.training_type t WHERE t.id = ANY(@ids)
            ON CONFLICT (affiliation_type_id, training_type_id) DO NOTHING
            """, new { affiliationTypeId, ids }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ComplianceRowData>> GetComplianceAsync(ComplianceCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<ComplianceRow>(s.Command($"""
            WITH held AS (
                SELECT DISTINCT a.person_id, a.affiliation_type_id
                  FROM mcm.person_affiliation a
                  JOIN mcm.person p ON p.id = a.person_id AND p.merged_into IS NULL
                 WHERE (a.started_on IS NULL OR a.started_on <= mcm.local_today())
                   AND (a.ended_on IS NULL OR a.ended_on >= mcm.local_today())
            ),
            latest AS ({LatestSql}),
            rows AS (
                SELECT h.person_id, h.affiliation_type_id, r.training_type_id, l.completed_on, l.expires_on,
                       CASE WHEN l.id IS NULL THEN 'missing' ELSE mcm.training_status(l.expires_on) END AS status
                  FROM held h
                  JOIN mcm.position_requirement r ON r.affiliation_type_id = h.affiliation_type_id
                  JOIN mcm.training_type rt ON rt.id = r.training_type_id AND NOT rt.retired
                  LEFT JOIN latest l ON l.person_id = h.person_id AND l.training_type_id = r.training_type_id
            ),
            people AS (
                SELECT person_id, bool_and(status IN ('current', 'expiring')) AS in_compliance
                  FROM rows GROUP BY person_id
            )
            SELECT x.person_id AS "PersonId", concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) AS "PersonName",
                   x.affiliation_type_id AS "AffiliationTypeId", a.name AS "PositionName",
                   x.training_type_id AS "TrainingTypeId", t.name AS "TrainingName", x.status AS "Status",
                   x.completed_on AS "CompletedOn", x.expires_on AS "ExpiresOn", pp.in_compliance AS "PersonInCompliance"
              FROM rows x
              JOIN people pp ON pp.person_id = x.person_id
              JOIN mcm.person p ON p.id = x.person_id
              JOIN mcm.affiliation_type a ON a.id = x.affiliation_type_id
              JOIN mcm.training_type t ON t.id = x.training_type_id
             WHERE (@position::uuid IS NULL OR x.affiliation_type_id = @position)
               AND (@status::text IS NULL OR x.status = @status)
               AND (@inCompliance::boolean IS NULL OR pp.in_compliance = @inCompliance)
               AND (@name::text IS NULL OR mcm.search_text(p.given_name || ' ' || p.family_name)
                        LIKE '%' || replace(replace(replace(mcm.search_text(@name), '\', '\\'), '%', '\%'), '_', '\_') || '%')
             ORDER BY p.family_name, p.given_name, x.person_id, a.sort_order, a.name, t.sort_order, t.name
            """, new
        {
            position = criteria.AffiliationTypeId,
            status = criteria.Status is null ? null : TrainingStatus.All.Contains(criteria.Status) ? criteria.Status
                : throw new ArgumentException("There is no such status.", nameof(criteria)),
            inCompliance = criteria.InCompliance,
            name = string.IsNullOrWhiteSpace(criteria.Name) ? null : criteria.Name.Trim(),
        }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new ComplianceRowData(r.PersonId, r.PersonName, r.AffiliationTypeId, r.PositionName,
            r.TrainingTypeId, r.TrainingName, r.Status, TaskDal.Date(r.CompletedOn), TaskDal.Date(r.ExpiresOn), r.PersonInCompliance))];
    }

    public async Task<IReadOnlyList<ExpiringTrainingData>> ListExpiringAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // A Director sees everyone who still holds a position; anyone else only their own.
        var rows = await s.Connection.QueryAsync<(Guid PersonId, string PersonName, string TrainingName, DateTime ExpiresOn, string Status)>(s.Command($"""
            WITH latest AS ({LatestSql})
            SELECT l.person_id, concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), t.name, l.expires_on,
                   mcm.training_status(l.expires_on)
              FROM latest l
              JOIN mcm.training_type t ON t.id = l.training_type_id AND NOT t.retired
              JOIN mcm.person p ON p.id = l.person_id AND p.merged_into IS NULL
             WHERE l.expires_on IS NOT NULL
               AND mcm.training_status(l.expires_on) IN ('expiring', 'expired')
               AND (l.person_id = (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId AND u.status = 'active')
                    OR (mcm.user_has_role(@userId, 'director')
                        AND EXISTS (SELECT 1 FROM mcm.person_affiliation a
                                     WHERE a.person_id = l.person_id
                                       AND (a.started_on IS NULL OR a.started_on <= mcm.local_today())
                                       AND (a.ended_on IS NULL OR a.ended_on >= mcm.local_today()))))
             -- Still renewable first, soonest first; then the expired, most recent first.
             ORDER BY mcm.training_status(l.expires_on) = 'expired',
                      CASE WHEN mcm.training_status(l.expires_on) = 'expired' THEN mcm.local_today() - l.expires_on
                           ELSE l.expires_on - mcm.local_today() END,
                      p.family_name, p.given_name
             LIMIT 200
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new ExpiringTrainingData(r.PersonId, r.PersonName, r.TrainingName, DateOnly.FromDateTime(r.ExpiresOn), r.Status))];
    }

    public async Task<Guid?> GetOwnPersonIdAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var id = await s.Connection.ExecuteScalarAsync<Guid?>(s.Command(
            "SELECT person_id FROM mcm.app_user WHERE id = @userId AND status = 'active'", new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task<int> GetReminderDaysAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var days = await s.Connection.ExecuteScalarAsync<int>(s.Command("SELECT mcm.training_reminder_days()", null, ct));
        await s.CommitAsync(ct);
        return days;
    }

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors can see or change this.");
    }

    private static DynamicParameters Args(DbSession s, Guid personId, PersonTrainingData t)
    {
        var args = new DynamicParameters();
        args.Add("userId", s.UserId);
        args.Add("personId", personId);
        args.Add("Id", t.Id);
        args.Add("TrainingTypeId", t.TrainingTypeId);
        args.Add("CompletedOn", t.CompletedOn.ToDateTime(TimeOnly.MinValue));
        args.Add("ExpiresOn", t.ExpiresOn?.ToDateTime(TimeOnly.MinValue));
        args.Add("Issuer", t.Issuer);
        args.Add("CertificateNumber", t.CertificateNumber);
        args.Add("Notes", t.Notes);
        args.Add("Version", t.Version);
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
            throw new ChangeRefusedException("A training can't expire before it was completed.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new ChangeRefusedException("That training isn't on the list.");
        }
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid TrainingTypeId { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public DateTime CompletedOn { get; set; }
        public DateTime? ExpiresOn { get; set; }
        public string? Issuer { get; set; }
        public string? CertificateNumber { get; set; }
        public string? Notes { get; set; }
        public string Status { get; set; } = TrainingStatus.Current;
        public long Version { get; set; }
        public int FileCount { get; set; }

        public PersonTrainingData ToData() => new(Id, TrainingTypeId, TypeName, Kind, DateOnly.FromDateTime(CompletedOn),
            TaskDal.Date(ExpiresOn), Issuer, CertificateNumber, Notes, Status, Version, FileCount);
    }

    private sealed class ComplianceRow
    {
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public Guid AffiliationTypeId { get; set; }
        public string PositionName { get; set; } = string.Empty;
        public Guid TrainingTypeId { get; set; }
        public string TrainingName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime? CompletedOn { get; set; }
        public DateTime? ExpiresOn { get; set; }
        public bool PersonInCompliance { get; set; }
    }
}
