using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Reads the audit logs for the History view, the audit search and the access and sign-in reports.</summary>
public sealed class AuditReportDal(DbSessionFactory sessions) : IAuditReportDal
{
    /// <summary>For each kind: its table, its visibility check, and the tables of rows that belong to it.</summary>
    private sealed record KindInfo(string Table, string CanSee, string? ParentColumn, string[] Children);

    private static readonly Dictionary<string, KindInfo> Kinds = new()
    {
        // A person's history is client data: a team member's is for Directors only (TEAM-8, TEAM-11).
        [HistoryKinds.Person] = new("mcm.person", "mcm.can_see_client_data", "person_id",
            ["mcm.person_alias", "mcm.person_language", "mcm.contact_method", "mcm.document_link",
             "mcm.person_affiliation", "mcm.person_skill", "mcm.person_training", "mcm.person_screening", "mcm.person_reference", "mcm.person_incident", "mcm.person_milestone",
             "mcm.person_organization", "mcm.professional_note", "mcm.person_vehicle", "mcm.pep", "mcm.pep_record", "mcm.pep_note", "mcm.pep_summary", "mcm.pep_highlight", "mcm.time_entry"]),
        [HistoryKinds.Inquiry] = new("mcm.inquiry", "mcm.can_see_inquiry", "inquiry_id",
            ["mcm.inquiry_status_history", "mcm.inquiry_help_request", "mcm.inquiry_tip", "mcm.inquiry_intake_form", "mcm.inquiry_intake_contact", "mcm.intake", "mcm.document_link", "mcm.tip_case"]),
        [HistoryKinds.Activity] = new("mcm.activity", "mcm.can_see_activity", null, []),
        [HistoryKinds.Task] = new("mcm.task", "mcm.can_see_task", null, []),
        [HistoryKinds.Document] = new("mcm.document", "mcm.can_see_document", "document_id", ["mcm.document_link"]),
        [HistoryKinds.Case] = new("mcm.case_file", "mcm.can_see_case", "case_id",
            ["mcm.case_status_history", "mcm.case_assignment", "mcm.intake", "mcm.case_participant", "mcm.external_reference", "mcm.missing_person_profile", "mcm.case_tag",
             "mcm.case_category_change", "mcm.case_closure_request", "mcm.consent", "mcm.publicity", "mcm.document_link", "mcm.tip_case",
             "mcm.background_finding"]),
        [HistoryKinds.Referral] = new("mcm.referral", "mcm.can_see_referral", "referral_id", ["mcm.referral_status_history"]),
    };

    /// <summary>
    /// The ids of a record and of the rows that belong to it. A child row's parent is found from
    /// its insert entry, which always holds the whole row (an update holds only what changed).
    /// </summary>
    /// <remarks>
    /// <c>@ids</c> is the record and, for a person, the records merged into it (PER-6): their
    /// history is the kept record's history too.
    /// </remarks>
    private static string RowsSql(KindInfo k) => k.ParentColumn is null
        ? "SELECT @table AS table_name, @id AS record_id"
        : $"""
          SELECT @table AS table_name, unnest(@ids) AS record_id
          UNION
          SELECT x.table_name, x.record_id FROM audit.change_log x
           WHERE x.table_name = ANY(@children) AND x.operation = 'insert' AND x.new_values ->> '{k.ParentColumn}' = ANY(@idTexts)
             -- A file link to a record the reader can't see (a protected tip, a case) stays hidden.
             AND (x.table_name <> 'mcm.document_link'
                  OR CASE WHEN x.new_values ->> 'team_record_id' IS NOT NULL
                          THEN mcm.can_see_team_record(@userId, x.new_values ->> 'team_kind', (x.new_values ->> 'team_record_id')::uuid)
                          ELSE mcm.can_see_link(@userId, (x.new_values ->> 'person_id')::uuid, (x.new_values ->> 'inquiry_id')::uuid,
                                                (x.new_values ->> 'case_id')::uuid) END)
             -- Training details are for Directors and the person (TEAM-14).
             AND (x.table_name <> 'mcm.person_training' OR mcm.can_see_training_details(@userId, @id))
             -- Screenings and references are for Directors only (TEAM-18, TEAM-22).
             AND (x.table_name NOT IN ('mcm.person_screening', 'mcm.person_reference', 'mcm.person_incident') OR mcm.user_has_role(@userId, 'director'))
             AND (x.table_name <> 'mcm.person_milestone' OR mcm.can_see_milestones(@userId, @id))
             -- The designation and the file's material are for the Directors (PEP-6, PEP-10): what is
             -- shared today may have been Directors only when an earlier version was written (PEP-14).
             AND (x.table_name NOT IN ('mcm.pep', 'mcm.pep_record', 'mcm.pep_note', 'mcm.pep_summary', 'mcm.pep_highlight')
                  OR (mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @id)))
             AND (x.table_name <> 'mcm.pep_highlight'
                  OR mcm.can_see_pep_item(@userId, x.new_values ->> 'item_kind', (x.new_values ->> 'item_id')::uuid))
             -- Hours are for the person and the Directors (VOL-5).
             AND (x.table_name <> 'mcm.time_entry' OR mcm.can_see_time(@userId, @id))
             -- An intake belongs to its inquiry: hidden from those who can't see it (TEAM-10, TEAM-11).
             AND (x.table_name <> 'mcm.intake' OR mcm.can_see_inquiry(@userId, (x.new_values ->> 'inquiry_id')::uuid))
          {(k.Table == "mcm.person" ? RelationshipRowsSql : "")}
          """;

    /// <summary>
    /// A person's relationships (PER-7) name them as person A or B, so they join the history of
    /// either. One is hidden unless the reader may see the client data of both people it links now
    /// (a merge may have moved it), or linked when it was removed.
    /// </summary>
    private const string RelationshipRowsSql = """
          UNION
          SELECT x.table_name, x.record_id FROM audit.change_log x
           WHERE x.table_name = 'mcm.person_relationship' AND x.operation = 'insert'
             AND (x.new_values ->> 'person_a_id' = ANY(@idTexts) OR x.new_values ->> 'person_b_id' = ANY(@idTexts))
             AND (SELECT bool_and(mcm.can_see_client_data(@userId, side.id::uuid))
                    FROM unnest(coalesce(
                         (SELECT ARRAY[r.person_a_id::text, r.person_b_id::text] FROM mcm.person_relationship r WHERE r.id = x.record_id),
                         (SELECT ARRAY[d.old_values ->> 'person_a_id', d.old_values ->> 'person_b_id'] FROM audit.change_log d
                           WHERE d.table_name = 'mcm.person_relationship' AND d.record_id = x.record_id AND d.operation = 'delete'
                           ORDER BY d.id DESC LIMIT 1),
                         ARRAY[x.new_values ->> 'person_a_id', x.new_values ->> 'person_b_id'])) AS side(id))
          """;

    public async Task<IReadOnlyList<ChangeEntryData>?> GetHistoryAsync(string kind, Guid id, CancellationToken ct = default)
    {
        var k = Kinds[HistoryKinds.Check(kind)];
        await using var s = await sessions.BeginAsync(ct);
        // The record must exist (a person merged into another is no longer shown) and be visible.
        var exists = kind == HistoryKinds.Person ? "id = @id AND merged_into IS NULL" : "id = @id";
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                $"SELECT EXISTS (SELECT 1 FROM {k.Table} WHERE {exists}) AND {k.CanSee}(@userId, @id)",
                new { userId = s.UserId, id }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var ids = await IdsAsync(s, kind, id, ct);
        // A person's history includes the files on their trainings, screenings and references,
        // shown to whoever may see each one, and the files on their PEP file's outside records and
        // notes, shown to the Directors (as the records and notes themselves).
        var teamFiles = kind == HistoryKinds.Person ? """

            UNION
            SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name = 'mcm.document_link' AND x.operation = 'insert'
               AND x.new_values ->> 'team_record_id' IN (
                   SELECT y.record_id::text FROM audit.change_log y
                    WHERE y.table_name IN ('mcm.person_training', 'mcm.person_screening', 'mcm.person_reference', 'mcm.person_incident',
                                           'mcm.pep_record', 'mcm.pep_note')
                      AND y.operation = 'insert' AND y.new_values ->> 'person_id' = ANY(@idTexts))
               AND CASE WHEN x.new_values ->> 'team_kind' IN ('pep_record', 'pep_note')
                        THEN mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @id)
                        ELSE mcm.can_see_team_record(@userId, x.new_values ->> 'team_kind', (x.new_values ->> 'team_record_id')::uuid) END
            UNION
            -- Merges into this record (PER-6).
            SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name = 'mcm.person_merge' AND x.operation = 'insert' AND x.new_values ->> 'kept_person_id' = ANY(@idTexts)
            """ : kind == HistoryKinds.Case ? """

            UNION
            SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name IN ('mcm.consent_covered_service', 'mcm.document_link') AND x.operation = 'insert'
               AND coalesce(x.new_values ->> 'consent_id',
                            CASE WHEN x.new_values ->> 'team_kind' IN ('consent', 'publicity', 'finding') THEN x.new_values ->> 'team_record_id' END) IN (
                   SELECT y.record_id::text FROM audit.change_log y
                    WHERE y.table_name IN ('mcm.consent', 'mcm.publicity', 'mcm.background_finding') AND y.operation = 'insert' AND y.new_values ->> 'case_id' = @idText)
            UNION
            -- Related-case links (LINK-4) name the case as either side.
            SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name = 'mcm.related_case' AND x.operation = 'insert'
               AND @idText IN (x.new_values ->> 'case_a', x.new_values ->> 'case_b')
            """ : string.Empty;
        var rows = await s.Connection.QueryAsync<ChangeRow>(s.Command($"""
            WITH rows AS ({RowsSql(k)}{teamFiles})
            SELECT c.id AS "Id", c.at AS "At", c.table_name AS "Table", c.record_id AS "RecordId", c.operation AS "Operation",
                   u.display_name AS "UserName", c.db_login AS "DbLogin",
                   -- PER-6: a change made to a record later merged into this one.
                   CASE WHEN c.table_name = 'mcm.person' THEN c.record_id <> @id
                        WHEN c.table_name = 'mcm.person_relationship'
                        THEN EXISTS (SELECT 1 FROM unnest(ARRAY[coalesce(c.new_values ->> 'person_a_id', c.old_values ->> 'person_a_id'),
                                                                coalesce(c.new_values ->> 'person_b_id', c.old_values ->> 'person_b_id')]) AS side(id)
                                      WHERE side.id <> @idText AND side.id = ANY(@idTexts))
                        ELSE coalesce(c.new_values ->> 'person_id', c.old_values ->> 'person_id') <> @idText
                             AND coalesce(c.new_values ->> 'person_id', c.old_values ->> 'person_id') = ANY(@idTexts) END AS "FromMerged",
                   -- TIP-2: a protected source's earlier values are left out for one who can't see it.
                   CASE WHEN hide.caller THEN (c.old_values - @sourceFields)::text
                        -- LINK-4: only Directors see why cases are related.
                        WHEN hide.reason THEN (c.old_values - ARRAY['reason', 'unlink_note'])::text
                        ELSE c.old_values::text END AS "OldValues",
                   CASE WHEN hide.caller THEN (c.new_values - @sourceFields)::text
                        WHEN hide.reason THEN (c.new_values - ARRAY['reason', 'unlink_note'])::text
                        ELSE c.new_values::text END AS "NewValues"
              FROM audit.change_log c
              JOIN rows r ON r.table_name = c.table_name AND r.record_id = c.record_id
              CROSS JOIN LATERAL (SELECT CASE c.table_name
                                             WHEN 'mcm.inquiry' THEN NOT mcm.can_see_tip_source(@userId, c.record_id)
                                             -- The source may have been on the intake form before it was protected.
                                             WHEN 'mcm.inquiry_intake_form' THEN NOT mcm.can_see_tip_source(@userId,
                                                 (SELECT (o.new_values ->> 'inquiry_id')::uuid FROM audit.change_log o
                                                   WHERE o.table_name = c.table_name AND o.record_id = c.record_id AND o.operation = 'insert' LIMIT 1))
                                             ELSE false END AS caller,
                                         c.table_name = 'mcm.related_case' AND NOT mcm.user_has_role(@userId, 'director') AS reason) hide
              LEFT JOIN mcm.app_user u ON u.id = c.user_id
              -- ...and a change to nothing but the caller isn't shown at all.
             WHERE NOT (hide.caller AND c.operation = 'update'
                        AND c.new_values - @sourceFields - ARRAY['updated_at', 'updated_by'] = jsonb_build_object())
             ORDER BY c.id
            """, new { table = k.Table, id, idText = id.ToString(), ids, idTexts = ids.Select(i => i.ToString()).ToArray(),
                children = k.Children, userId = s.UserId, sourceFields = SourceFields }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new ChangeEntryData(r.Id, InquiryDal.Utc(r.At), r.Table, r.RecordId, r.Operation,
            r.UserName, r.DbLogin, r.OldValues, r.NewValues, kind == HistoryKinds.Person && r.FromMerged == true))];
    }

    /// <summary>The record, and for a person the records merged into it (PER-6).</summary>
    private static async Task<Guid[]> IdsAsync(DbSession s, string kind, Guid id, CancellationToken ct)
        => kind == HistoryKinds.Person
            ? [id, .. await s.Connection.QueryAsync<Guid>(s.Command(
                "SELECT id FROM mcm.person WHERE merged_into = @id ORDER BY id", new { id }, ct))]
            : [id];

    /// <summary>What names the caller on an inquiry, and the person requesting assistance on its intake form (TIP-2).</summary>
    private static readonly string[] SourceFields =
    [
        "caller_name", "caller_phone", "caller_person_id", "requester_given_name", "requester_family_name",
        "requester_address", "requester_phone", "requester_email", "requester_relation",
    ];

    public async Task<IReadOnlyList<AccessEntryData>> GetViewersAsync(string kind, Guid id, CancellationToken ct = default)
    {
        var k = Kinds[HistoryKinds.Check(kind)];
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var ids = await IdsAsync(s, kind, id, ct);
        var rows = await s.Connection.QueryAsync<AccessRow>(s.Command($"""
            SELECT a.id AS "Id", a.at AS "At", u.display_name AS "UserName", a.action AS "Action",
                   a.record_type AS "RecordType", a.detail AS "Detail"
              FROM audit.access_log a
              LEFT JOIN mcm.app_user u ON u.id = a.user_id
             WHERE a.record_ids && @ids AND a.action IN ('view', 'view-file', 'download')
               AND {k.CanSee}(@userId, @id)
             ORDER BY a.id DESC
             LIMIT @limit
            """, new { userId = s.UserId, id, ids, limit = AuditLimits.Viewers }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new AccessEntryData(r.Id, InquiryDal.Utc(r.At), r.UserName, r.Action, r.RecordType, r.Detail))];
    }

    private const string SearchColumns = """
        "Log", "Id", "At", "UserId", "UserName", "What", "Subject", "RecordIds", "CaseId", "Detail"
        """;

    /// <summary>Access-log rows, shaped like search rows.</summary>
    private const string AccessRowsSql = """
        SELECT 'access' AS "Log", a.id AS "Id", a.at AS "At", a.user_id AS "UserId", u.display_name AS "UserName",
               a.action AS "What", a.record_type AS "Subject", coalesce(a.record_ids, '{}') AS "RecordIds",
               a.case_id AS "CaseId",
               CASE WHEN @isDirector OR a.action IN ('sign-in', 'sign-out', 'session-timeout', 'sign-in-refused', 'access-request', 'access-code-wrong', 'second-factor-wrong') THEN a.detail END AS "Detail"
          FROM audit.access_log a
          LEFT JOIN mcm.app_user u ON u.id = a.user_id
        """;

    /// <summary>Change-log rows, shaped like search rows: for an update, the changed fields' names only.</summary>
    private const string ChangeRowsSql = """
        SELECT 'change' AS "Log", c.id AS "Id", c.at AS "At", c.user_id AS "UserId",
               coalesce(u.display_name, c.db_login) AS "UserName",
               c.operation AS "What", c.table_name AS "Subject",
               CASE WHEN c.record_id IS NULL THEN '{}'::uuid[] ELSE ARRAY[c.record_id] END AS "RecordIds",
               NULL::uuid AS "CaseId",
               CASE WHEN c.operation = 'update'
                    THEN (SELECT string_agg(k, ', ' ORDER BY k) FROM jsonb_object_keys(c.new_values) k
                           WHERE k NOT IN ('updated_at', 'updated_by')) END AS "Detail"
          FROM audit.change_log c
          LEFT JOIN mcm.app_user u ON u.id = c.user_id
        """;

    public async Task<IReadOnlyList<AuditSearchRowData>> SearchAsync(AuditSearchCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var changeAction = criteria.Action is "insert" or "update" or "delete";
        var includeAccess = criteria.Log is null or "access" && !changeAction;
        var includeChange = criteria.Log is null or "change" && (criteria.Action is null || changeAction);
        await using var s = await sessions.BeginAsync(ct);
        // The Administrator may search, but an access entry's detail (search words, for example)
        // can hold client data, so only Directors see it.
        var isDirector = await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct));
        if (!isDirector && !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'administrator')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors and the Administrator can search the audit logs.");

        var parts = new List<string>();
        if (includeAccess)
            parts.Add($"""
                {AccessRowsSql}
                 WHERE (@user::uuid IS NULL OR a.user_id = @user) AND (@record::uuid IS NULL OR a.record_ids @> ARRAY[@record::uuid] OR a.case_id = @record)
                   AND (@action::text IS NULL OR a.action = @action)
                   AND (@from::timestamptz IS NULL OR a.at >= @from) AND (@to::timestamptz IS NULL OR a.at < @to)
                """);
        if (includeChange)
            parts.Add($"""
                {ChangeRowsSql}
                 WHERE (@user::uuid IS NULL OR c.user_id = @user) AND (@record::uuid IS NULL OR c.record_id = @record)
                   AND (@action::text IS NULL OR c.operation = @action)
                   AND (@from::timestamptz IS NULL OR c.at >= @from) AND (@to::timestamptz IS NULL OR c.at < @to)
                """);
        if (parts.Count == 0)
        {
            await s.CommitAsync(ct);
            return [];
        }
        var rows = await s.Connection.QueryAsync<SearchRow>(s.Command($"""
            SELECT {SearchColumns} FROM ({string.Join("\nUNION ALL\n", parts.Select(p => $"({p})"))}) x
             ORDER BY "At" DESC, "Id" DESC
             LIMIT @limit
            """, new
        {
            user = criteria.UserId,
            record = criteria.RecordId,
            action = criteria.Action,
            from = criteria.From?.UtcDateTime,
            to = criteria.To?.UtcDateTime,
            limit = Math.Clamp(criteria.Limit, 1, 1000),
            isDirector,
        }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<IReadOnlyList<AuditSearchRowData>> GetRecordAccessReportAsync(string kind, Guid id, DateTimeOffset? from,
        DateTimeOffset? to, Guid? userId, CancellationToken ct = default)
    {
        if (kind is not (HistoryKinds.Person or HistoryKinds.Inquiry or HistoryKinds.Case))
            throw new ArgumentException("The access report is for a person, an inquiry or a case.", nameof(kind));
        var k = Kinds[kind];
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        // Not on a record the Director can't see: their own (TEAM-11).
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {k.CanSee}(@userId, @id)", new { userId = s.UserId, id }, ct)))
            throw new RecordNotFoundException("This record doesn't exist, or you can't see it.");
        var ids = await IdsAsync(s, kind, id, ct);
        // The record, the rows that belong to it, and the records that hang off it: for an inquiry
        // or a case its activities, referrals, tasks and files; for a person their tasks and files; for a case
        // also the files on its consent forms and publicity.
        // From the change log as well as the current tables, so something unlinked or moved
        // later still counts: every row's insert entry holds the record it was made under.
        var column = kind switch { HistoryKinds.Inquiry => "inquiry_id", HistoryKinds.Case => "case_id", _ => "person_id" };
        var related = $"""
            UNION SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name IN ('mcm.activity', 'mcm.task', 'mcm.referral') AND x.operation = 'insert' AND x.new_values ->> '{column}' = ANY(@idTexts)
            UNION SELECT 'mcm.document', (x.new_values ->> 'document_id')::uuid FROM audit.change_log x
             WHERE x.table_name = 'mcm.document_link' AND x.operation = 'insert' AND x.new_values ->> '{column}' = ANY(@idTexts)
            UNION SELECT 'mcm.task', t.id FROM mcm.task t WHERE t.{column} = ANY(@ids)
            UNION SELECT x.table_name, x.record_id FROM audit.change_log x
             WHERE x.table_name = 'mcm.referral_status_history' AND x.operation = 'insert'
               AND x.new_values ->> 'referral_id' IN (
                   SELECT y.record_id::text FROM audit.change_log y
                    WHERE y.table_name = 'mcm.referral' AND y.operation = 'insert' AND y.new_values ->> '{column}' = ANY(@idTexts))
            UNION SELECT 'mcm.document', l.document_id FROM mcm.document_link l WHERE l.{column} = ANY(@ids)
            """ + kind switch
            {
                HistoryKinds.Inquiry => "\nUNION SELECT 'mcm.activity', a.id FROM mcm.activity a WHERE a.inquiry_id = @id"
                    + "\nUNION SELECT 'mcm.referral', r.id FROM mcm.referral r WHERE r.inquiry_id = @id",
                HistoryKinds.Case => "\nUNION SELECT 'mcm.activity', a.id FROM mcm.activity a WHERE a.case_id = @id"
                    + "\nUNION SELECT 'mcm.referral', r.id FROM mcm.referral r WHERE r.case_id = @id" + CaseRecordFilesSql,
                _ => TeamFilesSql,
            };
        var rows = await s.Connection.QueryAsync<SearchRow>(s.Command($"""
            WITH rows AS ({RowsSql(k)} {related}),
                 ids AS (SELECT array_agg(DISTINCT record_id) AS all_ids FROM rows)
            SELECT {SearchColumns} FROM (
                ({AccessRowsSql}, ids
                  -- For a case, also what was logged against it: lookups, exports, denied attempts.
                  WHERE ({(kind == HistoryKinds.Case ? "a.record_ids && ids.all_ids OR a.case_id = @id" : "a.record_ids && ids.all_ids")})
                    AND (@user::uuid IS NULL OR a.user_id = @user)
                    AND (@from::timestamptz IS NULL OR a.at >= @from) AND (@to::timestamptz IS NULL OR a.at < @to))
                UNION ALL
                ({ChangeRowsSql}
                  JOIN rows r ON r.table_name = c.table_name AND r.record_id = c.record_id
                  WHERE (@user::uuid IS NULL OR c.user_id = @user)
                    AND (@from::timestamptz IS NULL OR c.at >= @from) AND (@to::timestamptz IS NULL OR c.at < @to))
            ) x
            ORDER BY "At" DESC, "Id" DESC
            LIMIT @limit
            """, new
        {
            table = k.Table,
            id,
            idText = id.ToString(),
            ids,
            idTexts = ids.Select(i => i.ToString()).ToArray(),
            children = k.Children,
            user = userId,
            from = from?.UtcDateTime,
            to = to?.UtcDateTime,
            limit = AuditLimits.AccessReport,
            isDirector = true,
            userId = s.UserId,
        }, ct));
        await s.CommitAsync(ct);
        // The newest entries are kept when there are too many; they are shown in date order.
        return [.. rows.Reverse().Select(r => r.ToData())];
    }

    /// <summary>
    /// For a person's report: the files on their trainings, screenings and references, and on
    /// their PEP file's outside records and notes, whose links name that record rather than the person.
    /// </summary>
    private const string TeamFilesSql = """

        UNION SELECT 'mcm.document', (x.new_values ->> 'document_id')::uuid FROM audit.change_log x
         WHERE x.table_name = 'mcm.document_link' AND x.operation = 'insert'
           AND x.new_values ->> 'team_record_id' IN (
               SELECT y.record_id::text FROM audit.change_log y
                WHERE y.table_name IN ('mcm.person_training', 'mcm.person_screening', 'mcm.person_reference', 'mcm.person_incident',
                                       'mcm.pep_record', 'mcm.pep_note')
                  AND y.operation = 'insert' AND y.new_values ->> 'person_id' = ANY(@idTexts))
        UNION SELECT 'mcm.document', l.document_id FROM mcm.document_link l
         WHERE l.team_record_id IS NOT NULL AND mcm.team_record_person(l.team_kind, l.team_record_id) = ANY(@ids)
        """;

    /// <summary>
    /// For a case's report: the consent forms', publicity's and findings' rows and files, whose
    /// links name the form or the record rather than the case, and its related-case links.
    /// </summary>
    private const string CaseRecordFilesSql = """

        UNION SELECT x.table_name, x.record_id FROM audit.change_log x
         WHERE x.table_name = 'mcm.consent_covered_service' AND x.operation = 'insert'
           AND x.new_values ->> 'consent_id' IN (
               SELECT y.record_id::text FROM audit.change_log y
                WHERE y.table_name = 'mcm.consent' AND y.operation = 'insert' AND y.new_values ->> 'case_id' = @idText)
        UNION SELECT u.table_name, u.record_id FROM audit.change_log x
         CROSS JOIN LATERAL (VALUES ('mcm.document', (x.new_values ->> 'document_id')::uuid),
                                    ('mcm.document_link', x.record_id)) u(table_name, record_id)
         WHERE x.table_name = 'mcm.document_link' AND x.operation = 'insert'
           AND x.new_values ->> 'team_kind' IN ('consent', 'publicity', 'finding')
           AND x.new_values ->> 'team_record_id' IN (
               SELECT y.record_id::text FROM audit.change_log y
                WHERE y.table_name IN ('mcm.consent', 'mcm.publicity', 'mcm.background_finding') AND y.operation = 'insert' AND y.new_values ->> 'case_id' = @idText)
        UNION SELECT 'mcm.document', l.document_id FROM mcm.document_link l
         WHERE l.team_kind IN ('consent', 'publicity', 'finding') AND mcm.case_record_case(l.team_kind, l.team_record_id) = @id
        UNION SELECT x.table_name, x.record_id FROM audit.change_log x
         WHERE x.table_name = 'mcm.related_case' AND x.operation = 'insert'
           AND @idText IN (x.new_values ->> 'case_a', x.new_values ->> 'case_b')
        """;

    public async Task<IReadOnlyList<SignInSessionData>> GetSignInsAsync(Guid? userId, DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureDirectorAsync(s, ct);
        var rows = await s.Connection.QueryAsync<SignInRow>(s.Command("""
            SELECT a.user_id AS "UserId", u.display_name AS "UserName", a.session_id AS "SessionId", a.at AS "SignedInAt",
                   e.at AS "EndedAt", e.action AS "EndedBy", a.detail AS "Device"
              FROM audit.access_log a
              LEFT JOIN mcm.app_user u ON u.id = a.user_id
              LEFT JOIN LATERAL (
                  SELECT x.at, x.action FROM audit.access_log x
                   WHERE x.session_id = a.session_id AND x.action IN ('sign-out', 'session-timeout') AND x.at >= a.at
                   ORDER BY x.at LIMIT 1) e ON a.session_id IS NOT NULL
             WHERE a.action = 'sign-in' AND (@user::uuid IS NULL OR a.user_id = @user)
               AND (@from::timestamptz IS NULL OR a.at >= @from) AND (@to::timestamptz IS NULL OR a.at < @to)
             ORDER BY a.at DESC
             LIMIT @limit
            """, new { user = userId, from = from?.UtcDateTime, to = to?.UtcDateTime, limit = AuditLimits.SignIns }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new SignInSessionData(r.UserId, r.UserName, r.SessionId, InquiryDal.Utc(r.SignedInAt),
            r.EndedAt is { } end ? InquiryDal.Utc(end) : null, r.EndedBy, r.Device))];
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetLabelsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<(Guid Id, string Label)>(s.Command("""
            SELECT id, display_name FROM mcm.app_user WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.language WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.inquiry_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.activity_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.case_category WHERE id = ANY(@ids)
            UNION ALL SELECT id, mcm.tag_path(id) FROM mcm.tag WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.affiliation_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.skill WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.training_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.screening_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.incident_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.milestone_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.time_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.case_task_template WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.consent_service WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.publicity_type WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.organization WHERE id = ANY(@ids)
            UNION ALL SELECT id, name FROM mcm.professional_type WHERE id = ANY(@ids)
            UNION ALL SELECT o.id, g.name FROM mcm.person_organization o JOIN mcm.organization g ON g.id = o.organization_id WHERE o.id = ANY(@ids)
            UNION ALL SELECT x.id, mcm.team_record_label('publicity', x.id) FROM mcm.publicity x
                       WHERE x.id = ANY(@ids) AND mcm.can_see_case(@userId, x.case_id)
            UNION ALL SELECT f.id, mcm.team_record_label('finding', f.id) FROM mcm.background_finding f
                       WHERE f.id = ANY(@ids) AND mcm.can_see_case(@userId, f.case_id)
            UNION ALL SELECT k.id, mcm.team_record_label('consent', k.id) FROM mcm.consent k
                       WHERE k.id = ANY(@ids) AND mcm.can_see_case(@userId, k.case_id)
            UNION ALL SELECT r.id, mcm.team_record_label('pep_record', r.id) FROM mcm.pep_record r
                       WHERE r.id = ANY(@ids) AND mcm.can_see_pep_record(@userId, r.id)
            UNION ALL SELECT n.id, mcm.team_record_label('pep_note', n.id) FROM mcm.pep_note n
                       WHERE n.id = ANY(@ids) AND mcm.can_see_pep_note(@userId, n.id)
            UNION ALL SELECT x.id, mcm.team_record_label(x.kind, x.id)
                        FROM (SELECT id, 'training' AS kind FROM mcm.person_training WHERE id = ANY(@ids)
                              UNION ALL SELECT id, 'screening' FROM mcm.person_screening WHERE id = ANY(@ids)
                              UNION ALL SELECT id, 'reference' FROM mcm.person_reference WHERE id = ANY(@ids)
                              UNION ALL SELECT id, 'incident' FROM mcm.person_incident WHERE id = ANY(@ids)) x
                       WHERE mcm.can_see_team_record(@userId, x.kind, x.id)
            UNION ALL SELECT id, concat_ws(' ', nullif(given_name, ''), nullif(family_name, '')) FROM mcm.person
                       WHERE id = ANY(@ids) AND mcm.can_see_person(@userId, id)
            UNION ALL SELECT id, number FROM mcm.inquiry WHERE id = ANY(@ids) AND mcm.can_see_inquiry(@userId, id)
            UNION ALL SELECT id, number FROM mcm.case_file WHERE id = ANY(@ids) AND mcm.can_see_case(@userId, id)
            UNION ALL SELECT id, file_name FROM mcm.document WHERE id = ANY(@ids) AND mcm.can_see_document(@userId, id)
            """, new { ids = ids.ToArray(), userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        var labels = new Dictionary<Guid, string>();
        foreach (var (id, label) in rows)
            labels.TryAdd(id, label);
        return labels;
    }

    public async Task<IReadOnlyList<LookupData>> ListUsersAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director') OR mcm.user_has_role(@userId, 'administrator')",
                new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors and the Administrator can see this.");
        var rows = await s.Connection.QueryAsync<LookupData>(s.Command("""
            SELECT id AS "Id", display_name || CASE WHEN status <> 'active' THEN ' (no longer active)' ELSE '' END AS "Name",
                   NULL::text AS "Code"
              FROM mcm.app_user ORDER BY status <> 'active', display_name
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows];
    }

    private static async Task EnsureDirectorAsync(DbSession s, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only Directors can see this.");
    }

    private sealed class ChangeRow
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string Table { get; set; } = string.Empty;
        public Guid? RecordId { get; set; }
        public string Operation { get; set; } = string.Empty;
        public string? UserName { get; set; }
        public string DbLogin { get; set; } = string.Empty;
        public string? OldValues { get; set; }
        public string? NewValues { get; set; }
        public bool? FromMerged { get; set; }
    }

    private sealed class AccessRow
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string? UserName { get; set; }
        public string Action { get; set; } = string.Empty;
        public string? RecordType { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class SearchRow
    {
        public string Log { get; set; } = string.Empty;
        public long Id { get; set; }
        public DateTime At { get; set; }
        public Guid? UserId { get; set; }
        public string? UserName { get; set; }
        public string What { get; set; } = string.Empty;
        public string? Subject { get; set; }
        public Guid[] RecordIds { get; set; } = [];
        public Guid? CaseId { get; set; }
        public string? Detail { get; set; }

        public AuditSearchRowData ToData() => new(Log, Id, InquiryDal.Utc(At), UserId, UserName, What, Subject, RecordIds, CaseId, Detail);
    }

    private sealed class SignInRow
    {
        public Guid? UserId { get; set; }
        public string? UserName { get; set; }
        public string? SessionId { get; set; }
        public DateTime SignedInAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public string? EndedBy { get; set; }
        public string? Device { get; set; }
    }
}
