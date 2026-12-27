using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Vehicles on a person (LINK-1): client data, like the person's other names.</summary>
public sealed class VehicleDal(DbSessionFactory sessions) : IVehicleDal
{
    private const string NameSql =
        "coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)')";

    public async Task<PersonVehiclesData?> ListAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var access = await s.Connection.QuerySingleOrDefaultAsync<AccessRow>(s.Command("""
            SELECT mcm.can_see_client_data(@userId, p.id) AS "CanSee",
                   p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id) AS "CanEdit"
              FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        if (access is not { CanSee: true })
        {
            await s.CommitAsync(ct);
            return null;
        }
        var rows = await s.Connection.QueryAsync<VehicleSummaryData>(s.Command("""
            SELECT id AS "Id", make AS "Make", model AS "Model", color AS "Color", plate AS "Plate", plate_state AS "PlateState", year AS "Year"
              FROM mcm.person_vehicle WHERE person_id = @personId ORDER BY created_at, id
            """, new { personId }, ct));
        await s.CommitAsync(ct);
        return new PersonVehiclesData(access.CanEdit, [.. rows]);
    }

    public async Task<VehicleData?> GetAsync(Guid vehicleId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<VehicleRow>(s.Command($"""
            SELECT v.id AS "Id", v.person_id AS "PersonId", {NameSql} AS "PersonName", v.make AS "Make", v.model AS "Model",
                   v.color AS "Color", v.plate AS "Plate", v.plate_state AS "PlateState", v.notes AS "Notes", v.year AS "Year",
                   p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id) AS "CanEdit", v.xmin::text::bigint AS "Version"
              FROM mcm.person_vehicle v
              JOIN mcm.person p ON p.id = v.person_id
             WHERE v.id = @vehicleId AND p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id)
            """, new { vehicleId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return row is null ? null : new VehicleData(row.Id, row.PersonId, row.PersonName, row.Make, row.Model, row.Color,
            row.Plate, row.PlateState, row.Notes, row.CanEdit, row.Version, row.Year);
    }

    public async Task<string?> GetPersonNameForAddAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var name = await s.Connection.QuerySingleOrDefaultAsync<string?>(s.Command($"""
            SELECT {NameSql} FROM mcm.person p
             WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id)
               AND mcm.can_see_client_data(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return name;
    }

    public async Task<(Guid Id, long Version)> AddAsync(VehicleUpdate vehicle, CancellationToken ct = default)
    {
        var v = Check(vehicle);
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<IdVersionRow>(s.Command("""
            INSERT INTO mcm.person_vehicle (person_id, make, model, color, plate, plate_state, notes, year)
            SELECT p.id, @Make, @Model, @Color, @Plate, @PlateState, @Notes, @Year
              FROM mcm.person p
             WHERE p.id = @PersonId AND p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id)
               AND mcm.can_see_client_data(@userId, p.id)
            RETURNING id AS "Id", xmin::text::bigint AS "Version"
            """, Args(v, s.UserId), ct))
            ?? throw new RecordNotFoundException("That person doesn't exist, or you can't change their record.");
        await s.CommitAsync(ct);
        return (row.Id, row.Version);
    }

    public async Task<long> UpdateAsync(VehicleUpdate vehicle, CancellationToken ct = default)
    {
        var v = Check(vehicle);
        await using var s = await sessions.BeginAsync(ct);
        var version = await s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.person_vehicle v
               SET make = @Make, model = @Model, color = @Color, plate = @Plate, plate_state = @PlateState, notes = @Notes, year = @Year
              FROM mcm.person p
             WHERE v.id = @Id AND v.person_id = @PersonId AND p.id = v.person_id AND v.xmin::text::bigint = @Version
               AND p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id)
            RETURNING v.xmin::text::bigint
            """, Args(v, s.UserId), ct));
        if (version is null)
            await ThrowMissedAsync(s, v.Id, v.PersonId, ct);
        await s.CommitAsync(ct);
        return version!.Value;
    }

    public async Task DeleteAsync(Guid personId, Guid vehicleId, long version, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var removed = await s.Connection.ExecuteAsync(s.Command("""
            DELETE FROM mcm.person_vehicle v
             USING mcm.person p
             WHERE v.id = @vehicleId AND v.person_id = @personId AND p.id = v.person_id AND v.xmin::text::bigint = @version
               AND p.merged_into IS NULL AND mcm.can_edit_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id)
            """, new { vehicleId, personId, version, userId = s.UserId }, ct));
        if (removed == 0)
            await ThrowMissedAsync(s, vehicleId, personId, ct);
        await s.CommitAsync(ct);
    }

    private static async Task ThrowMissedAsync(DbSession s, Guid id, Guid personId, CancellationToken ct)
    {
        var canEdit = await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM mcm.person_vehicle v JOIN mcm.person p ON p.id = v.person_id
                            WHERE v.id = @id AND v.person_id = @personId AND p.merged_into IS NULL
                              AND mcm.can_edit_person(@userId, p.id) AND mcm.can_see_client_data(@userId, p.id))
            """, new { id, personId, userId = s.UserId }, ct));
        throw canEdit
            ? new ConcurrencyException("Someone else saved this vehicle after you opened it. Reload to see their changes, then make yours again.")
            : new RecordNotFoundException("That vehicle isn't on this person's record, or you can't change it.");
    }

    private static VehicleUpdate Check(VehicleUpdate v)
    {
        ArgumentNullException.ThrowIfNull(v);
        var c = v with
        {
            Make = Trim(v.Make),
            Model = Trim(v.Model),
            Color = Trim(v.Color),
            Plate = Trim(v.Plate),
            PlateState = Trim(v.PlateState),
            Notes = Trim(v.Notes),
            Year = Trim(v.Year),
        };
        if (c.Make is null && c.Model is null && c.Plate is null)
            throw new ChangeRefusedException("Give the make, the model or the plate.");
        if (c.Make?.Length > 100 || c.Model?.Length > 100 || c.Color?.Length > 100 || c.Plate?.Length > 20
            || c.PlateState?.Length > 50 || c.Year?.Length > 20 || c.Notes?.Length > 2000)
            throw new ChangeRefusedException("Some of the text is too long.");
        return c;
    }

    private static DynamicParameters Args(VehicleUpdate v, Guid? userId)
        => new(new { v.Id, v.PersonId, v.Make, v.Model, v.Color, v.Plate, v.PlateState, v.Notes, v.Version, v.Year, userId });

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class AccessRow
    {
        public bool CanSee { get; set; }
        public bool CanEdit { get; set; }
    }

    private sealed class VehicleRow
    {
        public Guid Id { get; set; }
        public Guid PersonId { get; set; }
        public string PersonName { get; set; } = string.Empty;
        public string? Make { get; set; }
        public string? Model { get; set; }
        public string? Color { get; set; }
        public string? Plate { get; set; }
        public string? PlateState { get; set; }
        public string? Year { get; set; }
        public string? Notes { get; set; }
        public bool CanEdit { get; set; }
        public long Version { get; set; }
    }

    private sealed class IdVersionRow
    {
        public Guid Id { get; set; }
        public long Version { get; set; }
    }
}

/// <summary>
/// Related cases (LINK-4). Only a Director who can see both cases links or unlinks them; whoever
/// sees either case sees the other's number and lead, not its contents (LINK-5).
/// </summary>
public sealed class RelatedCaseDal(DbSessionFactory sessions) : IRelatedCaseDal
{
    public async Task<RelatedCasesData?> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @caseId AND mcm.can_see_case(@userId, id))",
                new { caseId, userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var isDirector = await IsDirectorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<LinkRow>(s.Command("""
            SELECT r.id AS "LinkId", o.id AS "OtherCaseId", o.number AS "OtherNumber", o.status <> 'closed' AS "OtherIsOpen",
                   (SELECT string_agg(u.display_name, ', ' ORDER BY u.display_name)
                      FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = o.id AND a.is_lead AND a.ended_at IS NULL) AS "OtherLead",
                   mcm.can_see_case(@userId, o.id) AS "CanSee",
                   CASE WHEN @isDirector THEN r.reason END AS "Reason",
                   lb.display_name AS "LinkedByName", r.linked_at AS "LinkedAt"
              FROM mcm.related_case r
              JOIN mcm.case_file o ON o.id = CASE WHEN r.case_a = @caseId THEN r.case_b ELSE r.case_a END
              LEFT JOIN mcm.app_user lb ON lb.id = r.linked_by
             WHERE (r.case_a = @caseId OR r.case_b = @caseId) AND r.unlinked_at IS NULL
             ORDER BY o.number
            """, new { caseId, isDirector, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return new RelatedCasesData(isDirector, [.. rows.Select(r => new RelatedCaseData(r.LinkId, r.OtherCaseId, r.OtherNumber,
            r.OtherIsOpen, r.OtherLead, r.CanSee, r.Reason, r.LinkedByName,
            new DateTimeOffset(DateTime.SpecifyKind(r.LinkedAt, DateTimeKind.Utc))))]);
    }

    public async Task<Guid> LinkAsync(Guid caseId, string otherNumber, string reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(otherNumber);
        ArgumentNullException.ThrowIfNull(reason);
        reason = reason.Trim();
        if (reason.Length == 0)
            throw new ChangeRefusedException("Give the reason the cases are related.");
        if (reason.Length > 2000)
            throw new ChangeRefusedException("The reason is too long.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        // The number as typed, or else ignoring spaces, hyphens and case (as the case lookup does).
        var matches = (await s.Connection.QueryAsync<Guid>(s.Command("""
            SELECT id FROM mcm.case_file
             WHERE number = @number AND mcm.can_see_case(@userId, id)
            UNION ALL
            SELECT id FROM mcm.case_file
             WHERE NOT EXISTS (SELECT 1 FROM mcm.case_file WHERE number = @number AND mcm.can_see_case(@userId, id))
               AND lower(regexp_replace(number, '[\s-]', '', 'g')) = lower(regexp_replace(@number, '[\s-]', '', 'g'))
               AND mcm.can_see_case(@userId, id)
             LIMIT 2
            """, new { number = otherNumber.Trim(), userId = s.UserId }, ct))).ToList();
        if (matches.Count == 0)
            throw new ChangeRefusedException("There is no case with that number that you can see.");
        if (matches.Count > 1)
            throw new ChangeRefusedException("More than one case matches that number: type it exactly as shown on the case.");
        var other = matches[0];
        if (other == caseId)
            throw new ChangeRefusedException("A case can't be related to itself.");
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.case_file WHERE id = @caseId AND mcm.can_see_case(@userId, id))",
                new { caseId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        var (a, b) = (caseId, other);
        // Each pair is stored once, in Postgres's uuid order (case_a < case_b).
        var id = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command("""
            INSERT INTO mcm.related_case (case_a, case_b, reason, linked_by)
            SELECT least(@a, @b), greatest(@a, @b), @reason, @userId
            ON CONFLICT (case_a, case_b) WHERE unlinked_at IS NULL DO NOTHING
            RETURNING id
            """, new { a, b, reason, userId = s.UserId }, ct))
            ?? throw new ChangeRefusedException("These cases are already linked as related.");
        // LINK-4: the lead and assigned case workers of each case hear of it, each about their own case.
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
            SELECT DISTINCT a.user_id, 'related_case', 'case', a.case_id
              FROM mcm.case_assignment a
              JOIN mcm.app_user u ON u.id = a.user_id AND u.status = 'active'
             WHERE a.case_id IN (@a, @b) AND a.ended_at IS NULL AND a.user_id IS DISTINCT FROM @userId
               AND mcm.can_see_case(a.user_id, a.case_id)
            """, new { a, b, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UnlinkAsync(Guid caseId, Guid linkId, string? note, CancellationToken ct = default)
    {
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > 2000)
            throw new ChangeRefusedException("The note is too long.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var changed = await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.related_case
               SET unlinked_at = now(), unlinked_by = @userId, unlink_note = @note
             WHERE id = @linkId AND (case_a = @caseId OR case_b = @caseId) AND unlinked_at IS NULL
               AND mcm.can_see_case(@userId, case_a) AND mcm.can_see_case(@userId, case_b)
            """, new { linkId, caseId, note, userId = s.UserId }, ct));
        if (changed == 0)
            throw new RecordNotFoundException("That link isn't on this case any more, or you can't see both cases.");
        await s.CommitAsync(ct);
    }

    private static Task<bool> IsDirectorAsync(DbSession s, CancellationToken ct)
        => s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct));

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await IsDirectorAsync(s, ct))
            throw new ChangeRefusedException("Only a Director links or unlinks related cases (LINK-4).");
    }

    private sealed class LinkRow
    {
        public Guid LinkId { get; set; }
        public Guid OtherCaseId { get; set; }
        public string OtherNumber { get; set; } = string.Empty;
        public bool OtherIsOpen { get; set; }
        public string? OtherLead { get; set; }
        public bool CanSee { get; set; }
        public string? Reason { get; set; }
        public string? LinkedByName { get; set; }
        public DateTime LinkedAt { get; set; }
    }
}
