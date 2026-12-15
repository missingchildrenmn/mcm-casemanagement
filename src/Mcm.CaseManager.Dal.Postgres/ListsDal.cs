using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Shared checks for the Administrator's lists.</summary>
internal static class ListAdmin
{
    public static async Task EnsureAdministratorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'administrator')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the Administrator can change the lists.");
    }

    /// <summary>Tags and lists are read by those who work with records and by the Administrator.</summary>
    public static async Task EnsureReaderAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'intake') OR mcm.user_has_role(@userId, 'administrator')",
                new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("You can't see the lists.");
    }

    /// <summary>Runs a change, turning the database's own refusals into a message for the user.</summary>
    public static async Task<T> RefusalsAsync<T>(Func<Task<T>> change, string duplicateMessage)
    {
        try
        {
            return await change();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException(duplicateMessage);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            // A trigger's refusal (no constraint name) is already written for the user.
            throw new ChangeRefusedException(ex.ConstraintName is null ? ex.MessageText : "That name can't be used.");
        }
    }
}

public sealed class LookupAdminDal(DbSessionFactory sessions) : ILookupAdminDal
{
    private static string Definition(string list) => LookupLists.HasDefinition(list) ? "definition" : "NULL::text";

    private static string Code(string list) => list == LookupLists.InquiryTypes ? "code" : "NULL::text";

    private static string IsTeam(string list) => list == LookupLists.AffiliationTypes ? "is_team" : "false";

    private static string ConsentService(string list) => LookupLists.HasConsentService(list) ? "consent_service_id" : "NULL::uuid";

    private static string TrainingColumns(string list) => list switch
    {
        LookupLists.TrainingTypes => "kind AS \"TrainingKind\", validity_months AS \"ValidityMonths\", false AS \"Required\"",
        LookupLists.ScreeningTypes => "NULL::text AS \"TrainingKind\", validity_months AS \"ValidityMonths\", required AS \"Required\"",
        _ => "NULL::text AS \"TrainingKind\", NULL::integer AS \"ValidityMonths\", false AS \"Required\"",
    };

    private static string TaskColumns(string list) => LookupLists.HasTaskFields(list)
        ? "event AS \"TaskEvent\", due_days AS \"DueDays\", priority AS \"TaskPriority\""
        : "NULL::text AS \"TaskEvent\", NULL::integer AS \"DueDays\", NULL::text AS \"TaskPriority\"";

    private static string Columns(string list) => $"""
        id AS "Id", name AS "Name", {Definition(list)} AS "Definition", sort_order AS "SortOrder", retired AS "Retired",
        {Code(list)} AS "Code", xmin::text::bigint AS "Version", {IsTeam(list)} AS "IsTeam", {TrainingColumns(list)},
        {ConsentService(list)} AS "ConsentServiceId", {TaskColumns(list)}
        """;

    public async Task<IReadOnlyList<LookupItemData>> ListAsync(string list, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<Row>(s.Command(
            $"SELECT {Columns(list)} FROM mcm.{list} ORDER BY retired, sort_order, name", null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<LookupItemData?> GetAsync(string list, Guid id, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<Row>(s.Command(
            $"SELECT {Columns(list)} FROM mcm.{list} WHERE id = @id", new { id }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<(Guid Id, long Version)> InsertAsync(string list, LookupItemData item, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        ArgumentNullException.ThrowIfNull(item);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var definitionColumn = LookupLists.HasDefinition(list) ? ", definition" : string.Empty;
        var definitionValue = LookupLists.HasDefinition(list) ? ", @Definition" : string.Empty;
        if (list == LookupLists.AffiliationTypes)
        {
            definitionColumn += ", is_team";
            definitionValue += ", @IsTeam";
        }
        if (list == LookupLists.TrainingTypes)
        {
            definitionColumn += ", kind, validity_months";
            definitionValue += ", coalesce(@TrainingKind, 'training'), @ValidityMonths";
        }
        if (list == LookupLists.ScreeningTypes)
        {
            definitionColumn += ", validity_months, required";
            definitionValue += ", @ValidityMonths, @Required";
        }
        if (LookupLists.HasTaskFields(list))
        {
            definitionColumn += ", event, due_days, priority";
            definitionValue += ", @TaskEvent, @DueDays, @TaskPriority";
        }
        if (LookupLists.HasConsentService(list))
        {
            await EnsureServiceAsync(s, null, item.ConsentServiceId, list, ct);
            definitionColumn += ", consent_service_id";
            definitionValue += ", @ConsentServiceId";
        }
        var row = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleAsync<(Guid, long)>(s.Command($"""
            INSERT INTO mcm.{list} (name, sort_order, retired{definitionColumn})
            VALUES (@Name, @SortOrder, @Retired{definitionValue})
            RETURNING id, xmin::text::bigint
            """, item, ct)), "That name is already in this list.");
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(string list, LookupItemData item, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        ArgumentNullException.ThrowIfNull(item);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        // Coded types drive the detail tabs and review lists (the starting type, help requests, tips):
        // they can be renamed but not retired.
        if (list == LookupLists.InquiryTypes && item.Retired && await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT code IS NOT NULL FROM mcm.inquiry_type WHERE id = @Id", item, ct)))
            throw new ChangeRefusedException("This type has its own tab or review list, so it can be renamed but not retired.");
        // The "passed to agency" activity type (TIP-3) is recorded on tips: it stays offered, on inquiries too.
        if (list == LookupLists.ActivityTypes && (item.Retired || item.ConsentServiceId is not null) && await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT code IS NOT NULL FROM mcm.activity_type WHERE id = @Id", item, ct)))
            throw new ChangeRefusedException("The app relies on this kind of activity, so it can be renamed but not retired or tied to a consent form.");
        // Unticking "team" on a position someone has held would lift their protection, which
        // must never depend on a later edit (TEAM-12).
        if (list == LookupLists.AffiliationTypes && !item.IsTeam && await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT t.is_team AND EXISTS (SELECT 1 FROM mcm.person_affiliation a WHERE a.affiliation_type_id = t.id)
                  FROM mcm.affiliation_type t WHERE t.id = @Id
                """, item, ct)))
            throw new ChangeRefusedException("Someone has held this team position, so it stays a team position: their history stays protected.");
        var definition = LookupLists.HasDefinition(list) ? ", definition = @Definition" : string.Empty;
        if (list == LookupLists.AffiliationTypes)
            definition += ", is_team = @IsTeam";
        if (list == LookupLists.TrainingTypes)
            definition += ", kind = coalesce(@TrainingKind, 'training'), validity_months = @ValidityMonths";
        if (list == LookupLists.ScreeningTypes)
            definition += ", validity_months = @ValidityMonths, required = @Required";
        if (LookupLists.HasTaskFields(list))
            definition += ", event = @TaskEvent, due_days = @DueDays, priority = @TaskPriority";
        if (LookupLists.HasConsentService(list))
        {
            await EnsureServiceAsync(s, item.Id, item.ConsentServiceId, list, ct);
            definition += ", consent_service_id = @ConsentServiceId";
        }
        var version = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command($"""
            UPDATE mcm.{list}
               SET name = @Name, sort_order = @SortOrder, retired = @Retired{definition}
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, item, ct)), "That name is already in this list.");
        if (version is null)
            throw new ConcurrencyException("Someone else changed this entry after you opened it. Reload to see their change, then make yours again.");
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<IReadOnlyList<NameWarningData>> CheckNameAsync(string list, Guid? id, string name, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<NameWarningData>(s.Command($"""
            SELECT CASE WHEN mcm.normalize_name(name) = mcm.normalize_name(@name)
                        THEN CASE WHEN retired THEN 'retired' ELSE 'same_name' END
                        ELSE 'similar_name' END AS "Kind",
                   id AS "Id", name AS "Path", retired AS "Retired"
              FROM mcm.{list}
             WHERE id IS DISTINCT FROM @id AND mcm.normalize_name(@name) <> ''
               AND (mcm.name_stem(name) = mcm.name_stem(@name)
                    OR public.similarity(mcm.normalize_name(name), mcm.normalize_name(@name)) >= 0.5)
             ORDER BY 1, name
            """, new { id, name }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<DuplicateData>> ListDuplicatesAsync(string list, CancellationToken ct = default)
    {
        LookupLists.Check(list);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<DuplicateData>(s.Command($"""
            SELECT CASE WHEN mcm.normalize_name(a.name) = mcm.normalize_name(b.name) THEN 'same_name' ELSE 'similar_name' END AS "Kind",
                   a.id AS "FirstId", a.name AS "FirstPath", b.id AS "SecondId", b.name AS "SecondPath"
              FROM mcm.{list} a JOIN mcm.{list} b ON a.id < b.id
             WHERE mcm.name_stem(a.name) = mcm.name_stem(b.name)
                OR public.similarity(mcm.normalize_name(a.name), mcm.normalize_name(b.name)) >= 0.5
             ORDER BY a.name, b.name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    /// <summary>A retired service isn't offered, but an entry already naming it may keep it.</summary>
    private static async Task EnsureServiceAsync(DbSession s, Guid? id, Guid? serviceId, string list, CancellationToken ct)
    {
        if (serviceId is null)
            return;
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"""
                SELECT EXISTS (SELECT 1 FROM mcm.consent_service WHERE id = @serviceId AND NOT retired)
                    OR EXISTS (SELECT 1 FROM mcm.{list} WHERE id = @id AND consent_service_id = @serviceId)
                """, new { id, serviceId }, ct)))
            throw new ChangeRefusedException("Choose a service from the list.");
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Definition { get; set; }
        public int SortOrder { get; set; }
        public bool Retired { get; set; }
        public string? Code { get; set; }
        public long Version { get; set; }
        public bool IsTeam { get; set; }
        public string? TrainingKind { get; set; }
        public int? ValidityMonths { get; set; }
        public bool Required { get; set; }
        public Guid? ConsentServiceId { get; set; }
        public string? TaskEvent { get; set; }
        public int? DueDays { get; set; }
        public string? TaskPriority { get; set; }

        public LookupItemData ToData() => new(Id, Name, Definition, SortOrder, Retired, Code, Version, IsTeam, TrainingKind, ValidityMonths, Required, ConsentServiceId,
            TaskEvent, DueDays, TaskPriority);
    }
}

public sealed class TagDal(DbSessionFactory sessions) : ITagDal
{
    /// <summary>The tag columns; <c>@includeRetired</c> decides whether retired sub-tags are counted.</summary>
    private const string Columns = """
        t.id AS "Id", t.parent_id AS "ParentId", t.name AS "Name", t.definition AS "Definition", t.keywords AS "Keywords",
        t.sort_order AS "SortOrder", t.retired AS "Retired", mcm.tag_path(t.id) AS "Path",
        1 + (t.parent_id IS NOT NULL)::int
          + EXISTS (SELECT 1 FROM mcm.tag p WHERE p.id = t.parent_id AND p.parent_id IS NOT NULL)::int AS "Depth",
        (SELECT count(*) FROM mcm.tag c WHERE c.parent_id = t.id AND (@includeRetired OR NOT c.retired))::int AS "ChildCount",
        t.xmin::text::bigint AS "Version"
        """;

    public async Task<IReadOnlyList<TagData>> ListChildrenAsync(Guid? parentId, bool includeRetired, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            SELECT {Columns} FROM mcm.tag t
             WHERE t.parent_id IS NOT DISTINCT FROM @parentId AND (@includeRetired OR NOT t.retired)
             -- For picking (CASE-24): the most-used first, counting the cases carrying the tag or one
             -- under it now on cases the user can see; the Administrator's list keeps its own order.
             ORDER BY t.retired,
                      CASE WHEN @includeRetired THEN 0 ELSE -(
                          SELECT count(DISTINCT ct.case_id) FROM mcm.case_tag ct
                            JOIN mcm.tag x ON x.id = ct.tag_id
                            LEFT JOIN mcm.tag xp ON xp.id = x.parent_id
                           WHERE ct.removed_at IS NULL AND t.id IN (x.id, x.parent_id, xp.parent_id)
                             AND mcm.can_see_case(@userId, ct.case_id)) END,
                      t.sort_order, t.name
            """, new { parentId, includeRetired, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<TagData>> SearchAsync(string text, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        // A tag matches when its name or a keyword contains the words typed, or is close to them.
        // A tag found under a retired parent is left out with it.
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            WITH q AS (SELECT mcm.normalize_name(@text) AS n),
            scored AS (
                SELECT t.id,
                       greatest(
                           CASE WHEN mcm.normalize_name(t.name) = q.n THEN 3
                                WHEN mcm.normalize_name(t.name) LIKE q.n || '%' THEN 2.5
                                WHEN mcm.normalize_name(t.name) LIKE '%' || q.n || '%' THEN 2
                                ELSE public.similarity(mcm.normalize_name(t.name), q.n) END,
                           coalesce((SELECT max(CASE WHEN mcm.normalize_name(k) = q.n THEN 2.8
                                                     WHEN mcm.normalize_name(k) LIKE q.n || '%' THEN 2.2
                                                     ELSE public.similarity(mcm.normalize_name(k), q.n) END)
                                       FROM unnest(t.keywords) k), 0)) AS score
                  FROM mcm.tag t, q
                 WHERE q.n <> '' AND NOT t.retired
                   AND NOT EXISTS (SELECT 1 FROM mcm.tag p WHERE p.retired
                                      AND p.id IN (t.parent_id, (SELECT gp.parent_id FROM mcm.tag gp WHERE gp.id = t.parent_id)))
            )
            SELECT {Columns}
              FROM scored x JOIN mcm.tag t ON t.id = x.id
             WHERE x.score >= 0.4
             ORDER BY x.score DESC, mcm.tag_path(t.id)
             LIMIT @limit
            """, new { text, limit, includeRetired = false }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<TagData>> ListAllAsync(bool includeRetired, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<Row>(s.Command($"""
            SELECT {Columns} FROM mcm.tag t
             WHERE @includeRetired OR NOT t.retired
             ORDER BY mcm.tag_path(t.id)
            """, new { includeRetired }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<TagData>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
            return [];
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureReaderAsync(s, ct);
        var rows = await s.Connection.QueryAsync<Row>(s.Command(
            $"SELECT {Columns} FROM mcm.tag t WHERE t.id = ANY(@ids) ORDER BY mcm.tag_path(t.id)", new { ids = ids.ToArray(), includeRetired = true }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<TagData?> GetAsync(Guid id, CancellationToken ct = default)
        => (await GetManyAsync([id], ct)).SingleOrDefault();

    public async Task<(Guid Id, long Version)> InsertAsync(TagData tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tag);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var row = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleAsync<(Guid, long)>(s.Command("""
            INSERT INTO mcm.tag (parent_id, name, definition, keywords, sort_order, retired)
            VALUES (@ParentId, @Name, @Definition, @Keywords, @SortOrder, @Retired)
            RETURNING id, xmin::text::bigint
            """, Args(tag), ct)), SiblingMessage);
        await s.CommitAsync(ct);
        return row;
    }

    public async Task<long> UpdateAsync(TagData tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tag);
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var version = await ListAdmin.RefusalsAsync(() => s.Connection.QuerySingleOrDefaultAsync<long?>(s.Command("""
            UPDATE mcm.tag
               SET parent_id = @ParentId, name = @Name, definition = @Definition, keywords = @Keywords,
                   sort_order = @SortOrder, retired = @Retired
             WHERE id = @Id AND xmin::text::bigint = @Version
            RETURNING xmin::text::bigint
            """, Args(tag), ct)), SiblingMessage);
        if (version is null)
            throw new ConcurrencyException("Someone else changed this tag after you opened it. Reload to see their change, then make yours again.");
        await s.CommitAsync(ct);
        return version.Value;
    }

    public async Task<IReadOnlyList<NameWarningData>> CheckAsync(Guid? id, Guid? parentId, string name, IReadOnlyList<string> keywords, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<NameWarningData>(s.Command("""
            SELECT kind AS "Kind", tag_id AS "Id", path AS "Path", retired AS "Retired"
              FROM mcm.tag_redundancy(@id, @parentId, @name, @keywords)
            """, new { id, parentId, name, keywords = keywords.ToArray() }, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    public async Task<IReadOnlyList<DuplicateData>> ListDuplicatesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        // Each tag against every other; a pair found from both sides is listed once.
        var rows = await s.Connection.QueryAsync<DuplicateData>(s.Command("""
            SELECT DISTINCT ON (least(t.id, r.tag_id), greatest(t.id, r.tag_id))
                   r.kind AS "Kind", t.id AS "FirstId", mcm.tag_path(t.id) AS "FirstPath",
                   r.tag_id AS "SecondId", r.path AS "SecondPath"
              FROM mcm.tag t
              CROSS JOIN LATERAL mcm.tag_redundancy(t.id, t.parent_id, t.name, t.keywords) r
             ORDER BY least(t.id, r.tag_id), greatest(t.id, r.tag_id),
                      array_position(ARRAY['retired', 'same_name', 'parent', 'child', 'name_is_keyword', 'keyword_is_name', 'similar_name'], r.kind),
                      t.id
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.OrderBy(r => r.FirstPath, StringComparer.CurrentCultureIgnoreCase)];
    }

    private const string SiblingMessage = "There is already a tag with that name in the same place.";

    private static object Args(TagData t) => new
    {
        t.Id,
        t.ParentId,
        t.Name,
        t.Definition,
        Keywords = t.Keywords.ToArray(),
        t.SortOrder,
        t.Retired,
        t.Version,
    };

    private sealed class Row
    {
        public Guid Id { get; set; }
        public Guid? ParentId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Definition { get; set; }
        public string[] Keywords { get; set; } = [];
        public int SortOrder { get; set; }
        public bool Retired { get; set; }
        public string Path { get; set; } = string.Empty;
        public int Depth { get; set; }
        public int ChildCount { get; set; }
        public long Version { get; set; }

        public TagData ToData() => new(Id, ParentId, Name, Definition, Keywords, SortOrder, Retired, Path,
            Depth, ChildCount, Version);
    }
}
