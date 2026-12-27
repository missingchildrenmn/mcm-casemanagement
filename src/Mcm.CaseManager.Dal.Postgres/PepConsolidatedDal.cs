using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The Directors' consolidated file of a PEP (PEP-11) and its highlights (PEP-13). Directors who
/// may see the person's file only (PEP-14); each item is also one the Director may see.
/// </summary>
public sealed class PepConsolidatedDal(DbSessionFactory sessions) : IPepConsolidatedDal
{
    private const string MaySql = "SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, @personId)";

    // Every item that belongs on the file and that the user may see (with @all, every item whether
    // or not, to tell a highlight whose item left the file). Marking checks the item against it.
    private const string ItemsSql = """
        WITH items AS (
            SELECT 'case_participant' AS kind, cp.id, cp.created_at AS at, c.id AS case_id, c.number AS case_number,
                   NULL::uuid AS inquiry_id, NULL::text AS inquiry_number, cp.role AS title,
                   concat_ws(' · ', CASE WHEN cp.from_on IS NOT NULL OR cp.to_on IS NOT NULL
                                         THEN coalesce(to_char(cp.from_on, 'MM/DD/YYYY'), '?') || '–' || coalesce(to_char(cp.to_on, 'MM/DD/YYYY'), '') END,
                             nullif(btrim(cp.notes), '')) AS detail,
                   false AS unconfirmed
              FROM mcm.case_participant cp JOIN mcm.case_file c ON c.id = cp.case_id
             WHERE cp.person_id = @personId AND (@all OR mcm.can_see_case(@userId, c.id))
            UNION ALL
            SELECT 'background_finding', f.id, coalesce(f.record_date, f.checked_on)::timestamptz, c.id, c.number, NULL, NULL, f.record_type,
                   concat_ws(' · ', nullif(f.jurisdiction, ''), nullif(f.record_number, ''), nullif(f.description, ''),
                             CASE WHEN f.disposition IS NOT NULL THEN 'Disposition: ' || f.disposition END),
                   f.match_confidence <> 'confirmed'
              FROM mcm.background_finding f
              JOIN mcm.case_participant cp ON cp.id = f.case_participant_id
              JOIN mcm.case_file c ON c.id = f.case_id
             WHERE cp.person_id = @personId AND (@all OR mcm.can_see_case(@userId, c.id))
            UNION ALL
            SELECT 'inquiry', i.id, i.received_at, NULL, NULL, i.id, i.number, t.name,
                   string_agg(DISTINCT l.role, ',' ORDER BY l.role), false
              FROM mcm.person_links(@personId) l
              JOIN mcm.inquiry i ON i.id = l.inquiry_id
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE (@all OR mcm.can_see_inquiry(@userId, i.id))
               -- The source of a protected tip only for those who may know it (TIP-2).
               AND (@all OR l.role <> 'caller' OR NOT l.protected OR mcm.can_see_tip_source(@userId, i.id))
             GROUP BY i.id, i.received_at, i.number, t.name
            UNION ALL
            SELECT 'activity', a.id, a.occurred_at, c.id, c.number, i.id, i.number, at.name,
                   concat_ws(', ', CASE WHEN a.interpreter_person_id = @personId THEN 'interpreter' END,
                             CASE WHEN a.agency_person_id = @personId THEN 'agency contact' END),
                   false
              FROM mcm.activity a
              JOIN mcm.activity_type at ON at.id = a.type_id
              LEFT JOIN mcm.case_file c ON c.id = a.case_id
              LEFT JOIN mcm.inquiry i ON i.id = a.inquiry_id
             WHERE @personId IN (a.interpreter_person_id, a.agency_person_id) AND (@all OR mcm.can_see_activity(@userId, a.id))
            UNION ALL
            SELECT 'document', d.id, coalesce(d.document_date::timestamptz, d.uploaded_at), f.case_id, c.number, NULL, NULL, d.file_name,
                   concat_ws(' · ', CASE WHEN f.id IS NOT NULL THEN 'on a background finding' END, nullif(btrim(d.description), '')),
                   false
              FROM mcm.document_link l
              JOIN mcm.document d ON d.id = l.document_id
              LEFT JOIN mcm.background_finding f ON l.team_kind = 'finding' AND f.id = l.team_record_id
              LEFT JOIN mcm.case_participant cp ON cp.id = f.case_participant_id
              LEFT JOIN mcm.case_file c ON c.id = f.case_id
             WHERE (l.person_id = @personId OR cp.person_id = @personId) AND (@all OR mcm.can_see_document(@userId, d.id))
        )
        SELECT x.kind AS "Kind", x.id AS "Id", x.at AS "At", x.case_id AS "CaseId", x.case_number AS "CaseNumber",
               x.inquiry_id AS "InquiryId", x.inquiry_number AS "InquiryNumber", x.title AS "Title",
               nullif(x.detail, '') AS "Detail", x.unconfirmed AS "Unconfirmed",
               h.id AS "HighlightId", h.comment AS "HighlightComment"
          FROM (SELECT DISTINCT ON (kind, id) * FROM items ORDER BY kind, id, case_id IS NULL, case_number) x
          LEFT JOIN mcm.pep_highlight h ON h.person_id = @personId AND h.item_kind = x.kind AND h.item_id = x.id
         ORDER BY x.at DESC NULLS LAST, x.kind, x.id
        """;

    private const string IdentitySql = """
        SELECT 'name' AS "Section", a.kind AS "Kind", a.name AS "Value", NULL AS "Note", NULL::uuid AS "RelatedPersonId", 1 AS ord, a.created_at
          FROM mcm.person_alias a WHERE a.person_id = @personId
        UNION ALL
        SELECT 'contact', m.kind, m.value,
               concat_ws(', ', CASE m.safety WHEN 'unsafe' THEN 'unsafe to use' WHEN 'unknown' THEN 'safety unknown' END,
                         CASE WHEN NOT m.is_current THEN 'no longer current' END, nullif(btrim(m.instructions), '')), NULL, 2, m.created_at
          FROM mcm.contact_method m WHERE m.person_id = @personId
        UNION ALL
        SELECT 'vehicle', coalesce(nullif(concat_ws(' ', nullif(v.year, ''), nullif(v.color, ''), nullif(v.make, ''), nullif(v.model, '')), ''), 'vehicle'),
               coalesce(nullif(concat_ws(' ', nullif(v.plate, ''), nullif(v.plate_state, '')), ''), 'no plate'),
               nullif(btrim(v.notes), ''), NULL, 3, v.created_at
          FROM mcm.person_vehicle v WHERE v.person_id = @personId
        UNION ALL
        -- PER-7: relationships with people whose client data the Director may see.
        SELECT 'relationship', mcm.relationship_label(r.kind, r.person_a_id = @personId),
               coalesce(nullif(concat_ws(' ', nullif(o.given_name, ''), nullif(o.family_name, '')), ''), '(no name)'),
               nullif(btrim(r.notes), ''), o.id, 4, r.created_at
          FROM mcm.person_relationship r
          JOIN mcm.person o ON o.id = CASE WHEN r.person_a_id = @personId THEN r.person_b_id ELSE r.person_a_id END
         WHERE @personId IN (r.person_a_id, r.person_b_id) AND mcm.can_see_client_data(@userId, o.id)
        ORDER BY ord, created_at
        """;

    public async Task<PepConsolidatedData?> GetAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var args = new { personId, userId = s.UserId, all = false };
        var head = await s.Connection.QuerySingleOrDefaultAsync<HeadRow>(s.Command("""
            SELECT coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   p.birth_date AS "BirthDate", p.birth_year AS "BirthYear"
              FROM mcm.person p
             WHERE p.id = @personId AND p.merged_into IS NULL
               AND mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, p.id)
            """, args, ct));
        if (head is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var items = await s.Connection.QueryAsync<ItemRow>(s.Command(ItemsSql, args, ct));
        var identity = await s.Connection.QueryAsync<IdentityRow>(s.Command(IdentitySql, args, ct));
        var lost = await s.Connection.QueryAsync<LostRow>(s.Command($"""
            SELECT h.id AS "HighlightId", h.item_kind AS "Kind", h.comment AS "Comment", h.marked_at AS "MarkedAt"
              FROM mcm.pep_highlight h
             WHERE h.person_id = @personId
               -- Gone from the file for anyone (not merely hidden from this user), and nothing this user may not see.
               AND NOT EXISTS (SELECT 1 FROM ({ItemsSql.Replace("@all", "true", StringComparison.Ordinal)}) x WHERE x."Kind" = h.item_kind AND x."Id" = h.item_id)
               AND mcm.can_see_pep_item(@userId, h.item_kind, h.item_id)
             ORDER BY h.marked_at
            """, args, ct));
        await s.CommitAsync(ct);
        return new PepConsolidatedData(personId, head.Name, head.BirthDate is { } b ? DateOnly.FromDateTime(b) : null, head.BirthYear,
            [.. items.Select(i => i.ToData())],
            [.. identity.Select(i => new PepIdentityData(i.Section, i.Kind, i.Value, string.IsNullOrEmpty(i.Note) ? null : i.Note, i.RelatedPersonId))],
            [.. lost.Select(l => new PepLostHighlightData(l.HighlightId, l.Kind, l.Comment,
                new DateTimeOffset(DateTime.SpecifyKind(l.MarkedAt, DateTimeKind.Utc))))]);
    }

    public async Task<Guid> MarkAsync(Guid personId, string itemKind, Guid itemId, string? comment, CancellationToken ct = default)
    {
        if (!PepItemKinds.All.Contains(itemKind))
            throw new ChangeRefusedException("That can't be marked as a highlight.");
        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        if (comment?.Length > PepItemKinds.CommentLength)
            throw new ChangeRefusedException("The comment is too long.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayAsync(s, personId, ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"""
                SELECT EXISTS (SELECT 1 FROM ({ItemsSql}) x WHERE x."Kind" = @itemKind AND x."Id" = @itemId)
                """, new { personId, userId = s.UserId, itemKind, itemId, all = false }, ct)))
            throw new ChangeRefusedException("That isn't on this person's file.");
        var id = await s.Connection.QuerySingleOrDefaultAsync<Guid?>(s.Command("""
            UPDATE mcm.pep_highlight SET comment = @comment, marked_by = @userId, marked_at = now()
             WHERE person_id = @personId AND item_kind = @itemKind AND item_id = @itemId
            RETURNING id
            """, new { personId, itemKind, itemId, comment, userId = s.UserId }, ct))
            ?? await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.pep_highlight (person_id, item_kind, item_id, comment, marked_by)
                VALUES (@personId, @itemKind, @itemId, @comment, @userId)
                RETURNING id
                """, new { personId, itemKind, itemId, comment, userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    public async Task UnmarkAsync(Guid personId, Guid highlightId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayAsync(s, personId, ct);
        // Never a highlight on an item this Director may not see.
        if (await s.Connection.ExecuteAsync(s.Command("""
                DELETE FROM mcm.pep_highlight
                 WHERE id = @highlightId AND person_id = @personId AND mcm.can_see_pep_item(@userId, item_kind, item_id)
                """, new { highlightId, personId, userId = s.UserId }, ct)) == 0)
            throw new RecordNotFoundException("That highlight isn't on this file.");
        await s.CommitAsync(ct);
    }

    private static async Task EnsureMayAsync(DbSession s, Guid personId, CancellationToken ct)
    {
        // Lock the person, so highlights on one file change one at a time.
        if (await s.Connection.QuerySingleOrDefaultAsync<bool?>(s.Command("""
                SELECT mcm.user_has_role(@userId, 'director') AND mcm.can_see_pep_file(@userId, id)
                  FROM mcm.person WHERE id = @personId AND merged_into IS NULL FOR UPDATE
                """, new { personId, userId = s.UserId }, ct)) != true)
            throw new RecordNotFoundException("There is no file for this person that you can change.");
    }

    private sealed class HeadRow
    {
        public string Name { get; set; } = string.Empty;
        public DateTime? BirthDate { get; set; }
        public int? BirthYear { get; set; }
    }

    private sealed class ItemRow
    {
        public string Kind { get; set; } = string.Empty;
        public Guid Id { get; set; }
        public DateTime? At { get; set; }
        public Guid? CaseId { get; set; }
        public string? CaseNumber { get; set; }
        public Guid? InquiryId { get; set; }
        public string? InquiryNumber { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Detail { get; set; }
        public bool Unconfirmed { get; set; }
        public Guid? HighlightId { get; set; }
        public string? HighlightComment { get; set; }

        public PepItemData ToData() => new(Kind, Id, At is { } a ? new DateTimeOffset(DateTime.SpecifyKind(a, DateTimeKind.Utc)) : null,
            CaseId, CaseNumber, InquiryId, InquiryNumber, Title, Detail, Unconfirmed, HighlightId, HighlightComment);
    }

    private sealed class LostRow
    {
        public Guid HighlightId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string? Comment { get; set; }
        public DateTime MarkedAt { get; set; }
    }

    private sealed class IdentityRow
    {
        public string Section { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string? Note { get; set; }
        public Guid? RelatedPersonId { get; set; }
    }
}
