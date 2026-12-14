using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>PEP designations, requests and the shared file (PEP-1, PEP-2, PEP-6). The access rules are SQL functions.</summary>
public sealed class PepDal(DbSessionFactory sessions) : IPepDal
{
    /// <summary>A Director who sees the person in full (never their own record) designates or closes.</summary>
    private const string MayDesignateSql = """
        mcm.user_has_role(@userId, 'director')
        AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = @personId AND p.merged_into IS NULL)
        AND mcm.can_see_person(@userId, @personId) AND mcm.can_see_client_data(@userId, @personId)
        """;

    /// <summary>Cases the user can see that the person takes part in (or is linked to by a tip the user may see the source of).</summary>
    private const string RequestCasesSql = """
        SELECT DISTINCT c.id AS "CaseId", c.number AS "Number"
          FROM mcm.person_links(@personId) l
          JOIN mcm.case_file c ON c.id = l.case_id
         WHERE NOT l.protected AND mcm.can_see_case(@userId, c.id)
           AND @personId IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = @userId)
         ORDER BY c.number
        """;

    public async Task<PepStatusData?> GetStatusAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<StatusRow>(s.Command($"""
            SELECT mcm.can_see_pep_flag(@userId, p.id) AS "IsPep",
                   mcm.can_see_pep_file(@userId, p.id) AS "CanSeeFile",
                   {MayDesignateSql} AS "CanDesignate",
                   mcm.shows_do_not_disclose(@userId, p.id) AS "DoNotDisclose"
              FROM mcm.person p
             WHERE p.id = @personId AND p.merged_into IS NULL AND mcm.can_see_person(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        if (row is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        // Someone already designated needs no request.
        var cases = row.IsPep ? [] : (await s.Connection.QueryAsync<PepCaseChoice>(s.Command(RequestCasesSql,
            new { personId, userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        return new PepStatusData(row.IsPep, row.CanSeeFile, row.CanDesignate, cases, row.DoNotDisclose);
    }

    public async Task<PepFileData?> GetFileAsync(Guid personId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var head = await s.Connection.QuerySingleOrDefaultAsync<HeadRow>(s.Command("""
            SELECT coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   mcm.user_has_role(@userId, 'director') AS "Full",
                   mcm.is_pep(p.id) AS "IsOpen"
              FROM mcm.person p
             WHERE p.id = @personId AND mcm.can_see_pep_file(@userId, p.id)
            """, new { personId, userId = s.UserId }, ct));
        if (head is null)
        {
            await s.CommitAsync(ct);
            return null;
        }
        var args = new { personId, userId = s.UserId, full = head.Full };
        var designations = await s.Connection.QueryAsync<DesignationRow>(s.Command("""
            SELECT d.designated_at AS "DesignatedAt", db.display_name AS "DesignatedBy",
                   CASE WHEN @full THEN d.reason END AS "Reason",
                   d.closed_at AS "ClosedAt", cb.display_name AS "ClosedBy",
                   CASE WHEN @full THEN d.close_reason END AS "CloseReason"
              FROM mcm.pep d
              LEFT JOIN mcm.app_user db ON db.id = d.designated_by
              LEFT JOIN mcm.app_user cb ON cb.id = d.closed_by
             WHERE d.person_id = @personId
             ORDER BY d.designated_at DESC
            """, args, ct));
        // PEP-6: every linked case, but only its number, category, status and lead. A link only
        // a protected tip source makes is for the Directors.
        var cases = await s.Connection.QueryAsync<CaseRow>(s.Command("""
            SELECT c.id AS "CaseId", c.number AS "Number", cc.name AS "Category", c.status <> 'closed' AS "IsOpen",
                   (SELECT string_agg(u.display_name, ', ' ORDER BY u.display_name)
                      FROM mcm.case_assignment a JOIN mcm.app_user u ON u.id = a.user_id
                     WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL) AS "Lead",
                   string_agg(DISTINCT l.role, ',' ORDER BY l.role) AS "Roles",
                   mcm.can_see_case(@userId, c.id) AS "CanOpen",
                   c.opened_at AS "OpenedAt", c.closed_at AS "ClosedAt"
              FROM mcm.person_links(@personId) l
              JOIN mcm.case_file c ON c.id = l.case_id
              LEFT JOIN mcm.case_category cc ON cc.id = c.current_category_id
             WHERE @full OR NOT l.protected
             GROUP BY c.id, c.number, cc.name, c.status, c.opened_at, c.closed_at
             ORDER BY c.number
            """, args, ct));
        // Inquiries: the Directors see every one; others those they may see anyway.
        var inquiries = await s.Connection.QueryAsync<InquiryRow>(s.Command("""
            SELECT i.id AS "InquiryId", i.number AS "Number", t.name AS "Type", i.received_at AS "ReceivedAt",
                   string_agg(DISTINCT l.role, ',' ORDER BY l.role) AS "Role"
              FROM mcm.person_links(@personId) l
              JOIN mcm.inquiry i ON i.id = l.inquiry_id
              JOIN mcm.inquiry_type t ON t.id = i.type_id
             WHERE (@full OR (NOT l.protected AND mcm.can_see_inquiry(@userId, i.id)))
             GROUP BY i.id, i.number, t.name, i.received_at
             ORDER BY i.received_at DESC
            """, args, ct));
        // PEP-8: each closing and reopening, for the timeline (dates only), of the cases the user
        // may open; for the others the file keeps to their current opened and closed dates (PEP-6).
        var caseIds = cases.Where(c => c.CanOpen).Select(c => c.CaseId).ToArray();
        var changes = await s.Connection.QueryAsync<StatusRow2>(s.Command("""
            SELECT h.case_id AS "CaseId", h.changed_at AS "ChangedAt", h.to_status = 'closed' AS "Closed"
              FROM mcm.case_status_history h
             WHERE h.case_id = ANY(@caseIds)
               AND (h.to_status = 'closed' OR (h.to_status = 'open' AND h.from_status = 'closed'))
             ORDER BY h.changed_at
            """, new { caseIds }, ct));
        await s.CommitAsync(ct);
        return new PepFileData(personId, head.Name, head.Full, head.IsOpen,
            [.. designations.Select(d => new PepDesignationData(Utc(d.DesignatedAt), d.DesignatedBy, d.Reason,
                d.ClosedAt is { } c ? Utc(c) : null, d.ClosedBy, d.CloseReason))],
            [.. cases.Select(c => new PepCaseData(c.CaseId, c.Number, c.Category, c.IsOpen, c.Lead, c.Roles, c.CanOpen,
                Utc(c.OpenedAt), c.ClosedAt is { } closed ? Utc(closed) : null))],
            [.. inquiries.Select(i => new PepInquiryData(i.InquiryId, i.Number, i.Type, Utc(i.ReceivedAt), i.Role))],
            [.. changes.Select(c => new PepCaseStatusData(c.CaseId, Utc(c.ChangedAt), c.Closed))]);
    }

    public async Task<IReadOnlyList<PepListData>> ListFilesAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // The counts follow the file's own rules (GetFileAsync, PepRecordDal): a link only a
        // protected tip source makes counts for the Directors alone.
        var rows = await s.Connection.QueryAsync<ListRow>(s.Command("""
            WITH me AS (SELECT mcm.user_has_role(@userId, 'director') AS full)
            SELECT p.id AS "PersonId",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   mcm.is_pep(p.id) AS "IsOpen",
                   (SELECT max(d.designated_at) FROM mcm.pep d WHERE d.person_id = p.id) AS "DesignatedAt",
                   (SELECT count(DISTINCT l.case_id) FROM mcm.person_links(p.id) l
                     WHERE l.case_id IS NOT NULL AND (me.full OR NOT l.protected))::int AS "Cases",
                   (SELECT count(*) FROM mcm.pep_record r
                     WHERE r.person_id = p.id AND mcm.can_see_pep_record(@userId, r.id))::int AS "Records",
                   (SELECT count(DISTINCT l.inquiry_id) FROM mcm.person_links(p.id) l
                     WHERE l.inquiry_id IS NOT NULL
                       AND (me.full OR (NOT l.protected AND mcm.can_see_inquiry(@userId, l.inquiry_id))))::int AS "Inquiries",
                   mcm.shows_do_not_disclose(@userId, p.id) AS "DoNotDisclose"
              FROM mcm.person p CROSS JOIN me
             WHERE EXISTS (SELECT 1 FROM mcm.pep d WHERE d.person_id = p.id)
               AND mcm.can_see_pep_file(@userId, p.id)
             ORDER BY mcm.is_pep(p.id) DESC, p.family_name, p.given_name, p.id
            """, new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new PepListData(r.PersonId, r.Name, r.IsOpen, Utc(r.DesignatedAt), r.Cases, r.Records, r.Inquiries, r.DoNotDisclose))];
    }

    public async Task DesignateAsync(Guid personId, string reason, CancellationToken ct = default)
    {
        reason = Checked(reason, "Give the reason for the designation.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayDesignateAsync(s, personId, ct);
        try
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.pep (person_id, reason, designated_by) VALUES (@personId, @reason, @userId)",
                new { personId, reason, userId = s.UserId }, ct));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ChangeRefusedException("This person is already designated.");
        }
        await s.CommitAsync(ct);
    }

    public async Task CloseAsync(Guid personId, string reason, CancellationToken ct = default)
    {
        reason = Checked(reason, "Give the reason for closing the designation.");
        await using var s = await sessions.BeginAsync(ct);
        await EnsureMayDesignateAsync(s, personId, ct);
        var closed = await s.Connection.ExecuteAsync(s.Command("""
            UPDATE mcm.pep SET closed_at = now(), closed_by = @userId, close_reason = @reason
             WHERE person_id = @personId AND closed_at IS NULL
            """, new { personId, reason, userId = s.UserId }, ct));
        if (closed == 0)
            throw new ChangeRefusedException("This person isn't designated.");
        await s.CommitAsync(ct);
    }

    public async Task<Guid> RequestAsync(Guid personId, Guid caseId, string note, CancellationToken ct = default)
    {
        note = Checked(note, "Say why you're asking.");
        await using var s = await sessions.BeginAsync(ct);
        var cases = await s.Connection.QueryAsync<PepCaseChoice>(s.Command(RequestCasesSql, new { personId, userId = s.UserId }, ct));
        if (!cases.Any(c => c.CaseId == caseId)
            || !await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM mcm.person WHERE id = @personId AND merged_into IS NULL AND mcm.can_see_person(@userId, id))",
                new { personId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That person isn't on a case you can see.");
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.pep_request (person_id, case_id, note, requested_by) VALUES (@personId, @caseId, @note, @userId)
            RETURNING id
            """, new { personId, caseId, note, userId = s.UserId }, ct));
        // The request is an alert to the Directors (never to the person themself).
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
            SELECT u.id, 'pep_request', 'person', @personId
              FROM mcm.app_user u
              JOIN mcm.app_user_role r ON r.user_id = u.id AND r.role = 'director'
             WHERE u.status = 'active' AND u.person_id IS DISTINCT FROM @personId
            """, new { personId }, ct));
        await s.CommitAsync(ct);
        return id;
    }

    private static string Checked(string text, string missing)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Trim();
        if (text.Length == 0)
            throw new ChangeRefusedException(missing);
        if (text.Length > PepLimits.Reason)
            throw new ChangeRefusedException("That is too long.");
        return text;
    }

    private static async Task EnsureMayDesignateAsync(DbSession s, Guid personId, CancellationToken ct)
    {
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command($"SELECT {MayDesignateSql}",
                new { personId, userId = s.UserId }, ct)))
            throw new RecordNotFoundException("That person doesn't exist, or you can't designate them.");
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private sealed class StatusRow
    {
        public bool IsPep { get; set; }
        public bool CanSeeFile { get; set; }
        public bool CanDesignate { get; set; }
        public bool DoNotDisclose { get; set; }
    }

    private sealed class HeadRow
    {
        public string Name { get; set; } = string.Empty;
        public bool Full { get; set; }
        public bool IsOpen { get; set; }
    }

    private sealed class DesignationRow
    {
        public DateTime DesignatedAt { get; set; }
        public string? DesignatedBy { get; set; }
        public string? Reason { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? ClosedBy { get; set; }
        public string? CloseReason { get; set; }
    }

    private sealed class CaseRow
    {
        public Guid CaseId { get; set; }
        public string Number { get; set; } = string.Empty;
        public string? Category { get; set; }
        public bool IsOpen { get; set; }
        public string? Lead { get; set; }
        public string Roles { get; set; } = string.Empty;
        public bool CanOpen { get; set; }
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
    }

    private sealed class StatusRow2
    {
        public Guid CaseId { get; set; }
        public DateTime ChangedAt { get; set; }
        public bool Closed { get; set; }
    }

    private sealed class ListRow
    {
        public bool DoNotDisclose { get; set; }
        public Guid PersonId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsOpen { get; set; }
        public DateTime DesignatedAt { get; set; }
        public int Cases { get; set; }
        public int Records { get; set; }
        public int Inquiries { get; set; }
    }

    private sealed class InquiryRow
    {
        public Guid InquiryId { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public DateTime ReceivedAt { get; set; }
        public string Role { get; set; } = string.Empty;
    }
}
