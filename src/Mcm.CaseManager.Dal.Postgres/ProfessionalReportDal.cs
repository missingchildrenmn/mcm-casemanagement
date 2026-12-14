using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The professional contact report (PRO-3). Contacts are what PRO-2 counts on a professional's
/// page: the cases they take part in, the referrals they were the contact for, and the activities
/// they interpreted at or a tip was passed to them in. An organization's are the referrals to it,
/// the tips passed to it, and the cases its people took part in while connected to it. Everything
/// is counted over what the Director may see (mcm.can_see_case, can_see_referral,
/// can_see_activity), so a case they take part in (TEAM-11) is left out.
/// </summary>
public sealed class ProfessionalReportDal(DbSessionFactory sessions) : IProfessionalReportDal
{
    /// <summary>The professionals in scope, and their contacts in the period.</summary>
    private const string ProfessionalItems = """
        pro AS (
            SELECT DISTINCT o.person_id
              FROM mcm.person_organization o
              JOIN mcm.organization g ON g.id = o.organization_id
              JOIN mcm.person p ON p.id = o.person_id AND p.merged_into IS NULL
             WHERE (@typeId::uuid IS NULL OR o.professional_type_id = @typeId)
               AND (@orgKind::text IS NULL OR g.kind = @orgKind)
               AND (@orgId::uuid IS NULL OR o.organization_id = @orgId)),
        items AS (
            -- A case counts once, from the day they joined it.
            SELECT cp.person_id, 'case' AS kind, cp.case_id AS item_id, cp.case_id,
                   min(coalesce(cp.from_on, (cp.created_at AT TIME ZONE 'America/Chicago')::date)) AS on_date
              FROM mcm.case_participant cp JOIN pro ON pro.person_id = cp.person_id
             WHERE mcm.can_see_case(@userId, cp.case_id)
             GROUP BY cp.person_id, cp.case_id
            UNION
            SELECT r.contact_person_id, 'referral', r.id, r.case_id, r.referred_on
              FROM mcm.referral r JOIN pro ON pro.person_id = r.contact_person_id
             WHERE mcm.can_see_referral(@userId, r.id)
            UNION
            SELECT x.person_id, 'activity', a.id, a.case_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date
              FROM mcm.activity a
             CROSS JOIN LATERAL (VALUES (a.interpreter_person_id), (a.agency_person_id)) x (person_id)
              JOIN pro ON pro.person_id = x.person_id
             WHERE mcm.can_see_activity(@userId, a.id)),
        inperiod AS (SELECT * FROM items WHERE on_date BETWEEN @from AND @to)
        """;

    /// <summary>
    /// The organizations' contacts in the period. With a professional type chosen, only those of
    /// its people of that type: their cases, and referrals and tips where they were the contact.
    /// </summary>
    private const string OrganizationItems = """
        oitems AS (
            SELECT r.organization_id AS org_id, 'referral' AS kind, r.id AS item_id, r.case_id, r.referred_on AS on_date
              FROM mcm.referral r
             WHERE r.referred_on BETWEEN @from AND @to
               AND (@orgId::uuid IS NULL OR r.organization_id = @orgId)
               AND mcm.can_see_referral(@userId, r.id)
               AND (@typeId::uuid IS NULL OR EXISTS (
                    SELECT 1 FROM mcm.person_organization po
                     WHERE po.person_id = r.contact_person_id AND po.organization_id = r.organization_id
                       AND po.professional_type_id = @typeId))
            UNION
            SELECT a.agency_organization_id, 'activity', a.id, a.case_id, (a.occurred_at AT TIME ZONE 'America/Chicago')::date
              FROM mcm.activity a
             WHERE a.agency_organization_id IS NOT NULL
               AND (@orgId::uuid IS NULL OR a.agency_organization_id = @orgId)
               AND a.occurred_at < (@to + 2)::timestamp AND a.occurred_at > (@from - 2)::timestamp
               AND mcm.can_see_activity(@userId, a.id)
               AND (@typeId::uuid IS NULL OR EXISTS (
                    SELECT 1 FROM mcm.person_organization po
                     WHERE po.person_id = a.agency_person_id AND po.organization_id = a.agency_organization_id
                       AND po.professional_type_id = @typeId))
            UNION
            -- Its people's cases, while they were connected to it.
            SELECT o.organization_id, 'case', cp.case_id, cp.case_id, min(x.on_date)
              FROM mcm.case_participant cp
              JOIN mcm.person p ON p.id = cp.person_id AND p.merged_into IS NULL
             CROSS JOIN LATERAL (SELECT coalesce(cp.from_on, (cp.created_at AT TIME ZONE 'America/Chicago')::date) AS on_date) x
              JOIN mcm.person_organization o ON o.person_id = cp.person_id
                   AND (@orgId::uuid IS NULL OR o.organization_id = @orgId)
                   AND (o.from_on IS NULL OR o.from_on <= x.on_date) AND (o.to_on IS NULL OR o.to_on >= x.on_date)
                   AND (@typeId::uuid IS NULL OR o.professional_type_id = @typeId)
             WHERE mcm.can_see_case(@userId, cp.case_id)
             GROUP BY o.organization_id, cp.case_id),
        oinperiod AS (
            SELECT i.*, g.name, g.kind AS org_kind
              FROM oitems i JOIN mcm.organization g ON g.id = i.org_id
             WHERE i.on_date BETWEEN @from AND @to
               AND (@orgKind::text IS NULL OR g.kind = @orgKind)
               AND (@orgId::uuid IS NULL OR g.id = @orgId))
        """;

    public async Task<ProfessionalReportData?> GetAsync(ProfessionalReportCriteria criteria, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command("SELECT mcm.user_has_role(@userId, 'director')", new { userId = s.UserId }, ct)))
        {
            await s.CommitAsync(ct);
            return null;
        }
        var args = new
        {
            userId = s.UserId,
            from = criteria.From,
            to = criteria.To,
            typeId = criteria.ProfessionalTypeId,
            orgKind = criteria.OrganizationKind,
            orgId = criteria.OrganizationId,
        };
        var rows = new List<ReportRow>();
        rows.AddRange(await s.Connection.QueryAsync<ReportRow>(s.Command($"""
            WITH {ProfessionalItems}
            SELECT 'professional' AS "Kind", i.person_id AS "Id",
                   coalesce(nullif(concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')), ''), '(no name)') AS "Name",
                   (SELECT string_agg(g.name || coalesce(' (' || t.name || ')', ''), '; ' ORDER BY g.name)
                      FROM mcm.person_organization o
                      JOIN mcm.organization g ON g.id = o.organization_id
                      LEFT JOIN mcm.professional_type t ON t.id = o.professional_type_id
                     WHERE o.person_id = i.person_id) AS "Detail",
                   1 AS "Members", count(*)::int AS "Contacts", count(DISTINCT i.case_id)::int AS "Cases",
                   min(i.on_date) AS "First", max(i.on_date) AS "Last",
                   string_agg(DISTINCT c.number, ', ' ORDER BY c.number) AS "CaseNumbers",
                   coalesce(array_agg(DISTINCT i.case_id) FILTER (WHERE i.case_id IS NOT NULL), ARRAY[]::uuid[]) AS "CaseIds",
                   (SELECT coalesce(array_agg(DISTINCT o.organization_id), ARRAY[]::uuid[])
                      FROM mcm.person_organization o WHERE o.person_id = i.person_id) AS "OrganizationIds"
              FROM inperiod i
              JOIN mcm.person p ON p.id = i.person_id
              LEFT JOIN mcm.case_file c ON c.id = i.case_id
             GROUP BY i.person_id, p.given_name, p.family_name
             ORDER BY count(*) DESC, 3
            """, args, ct)));
        rows.AddRange(await s.Connection.QueryAsync<ReportRow>(s.Command($"""
            WITH {ProfessionalItems}
            SELECT 'professional_type' AS "Kind", NULL::uuid AS "Id", t.name AS "Name", NULL AS "Detail",
                   count(DISTINCT i.person_id)::int AS "Members",
                   count(DISTINCT i.person_id::text || i.kind || i.item_id::text)::int AS "Contacts",
                   count(DISTINCT i.case_id)::int AS "Cases", min(i.on_date) AS "First", max(i.on_date) AS "Last",
                   NULL AS "CaseNumbers", ARRAY[]::uuid[] AS "CaseIds"
              FROM inperiod i
              -- Their types at the organizations in scope only.
              JOIN (SELECT DISTINCT po.person_id, po.professional_type_id
                      FROM mcm.person_organization po JOIN mcm.organization g ON g.id = po.organization_id
                     WHERE po.professional_type_id IS NOT NULL
                       AND (@typeId::uuid IS NULL OR po.professional_type_id = @typeId)
                       AND (@orgKind::text IS NULL OR g.kind = @orgKind)
                       AND (@orgId::uuid IS NULL OR g.id = @orgId)) pt
                ON pt.person_id = i.person_id
              JOIN mcm.professional_type t ON t.id = pt.professional_type_id
             GROUP BY t.name, t.sort_order
             ORDER BY t.sort_order, t.name
            """, args, ct)));
        rows.AddRange(await s.Connection.QueryAsync<ReportRow>(s.Command($"""
            WITH {OrganizationItems}
            SELECT 'organization' AS "Kind", i.org_id AS "Id", i.name AS "Name", i.org_kind AS "Detail",
                   1 AS "Members", count(*)::int AS "Contacts", count(DISTINCT i.case_id)::int AS "Cases",
                   min(i.on_date) AS "First", max(i.on_date) AS "Last",
                   string_agg(DISTINCT c.number, ', ' ORDER BY c.number) AS "CaseNumbers",
                   coalesce(array_agg(DISTINCT i.case_id) FILTER (WHERE i.case_id IS NOT NULL), ARRAY[]::uuid[]) AS "CaseIds",
                   ARRAY[i.org_id] AS "OrganizationIds"
              FROM oinperiod i
              LEFT JOIN mcm.case_file c ON c.id = i.case_id
             GROUP BY i.org_id, i.name, i.org_kind
             ORDER BY count(*) DESC, 3
            """, args, ct)));
        rows.AddRange(await s.Connection.QueryAsync<ReportRow>(s.Command($"""
            WITH {OrganizationItems}
            SELECT 'organization_kind' AS "Kind", NULL::uuid AS "Id", i.org_kind AS "Name", NULL AS "Detail",
                   count(DISTINCT i.org_id)::int AS "Members", count(*)::int AS "Contacts",
                   count(DISTINCT i.case_id)::int AS "Cases", min(i.on_date) AS "First", max(i.on_date) AS "Last",
                   NULL AS "CaseNumbers", ARRAY[]::uuid[] AS "CaseIds"
              FROM oinperiod i
             GROUP BY i.org_kind
             ORDER BY count(*) DESC, 3
            """, args, ct)));
        // The filters' choices: every type and organization, so a retired one in the report can be picked.
        var types = await s.Connection.QueryAsync<(Guid Id, string Name)>(s.Command("""
            SELECT id, name || CASE WHEN retired THEN ' (retired)' ELSE '' END FROM mcm.professional_type ORDER BY retired, sort_order, name
            """, null, ct));
        var organizations = await s.Connection.QueryAsync<(Guid Id, string Name)>(s.Command("""
            SELECT id, name || CASE WHEN retired THEN ' (retired)' ELSE '' END FROM mcm.organization ORDER BY retired, lower(name)
            """, null, ct));
        await s.CommitAsync(ct);
        return new ProfessionalReportData(
            [.. rows.Select(r => new ProfessionalReportRow(r.Kind, r.Id, r.Name, r.Detail, r.Members, r.Contacts, r.Cases,
                r.First is { } f ? DateOnly.FromDateTime(f) : null, r.Last is { } l ? DateOnly.FromDateTime(l) : null, r.CaseNumbers,
                r.CaseIds ?? [], r.OrganizationIds ?? []))],
            [.. types.Select(t => new LookupData(t.Id, t.Name, null))],
            [.. organizations.Select(o => new LookupData(o.Id, o.Name, null))]);
    }

    private sealed class ReportRow
    {
        public string Kind { get; set; } = string.Empty;
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Detail { get; set; }
        public int Members { get; set; }
        public int Contacts { get; set; }
        public int Cases { get; set; }
        public DateTime? First { get; set; }
        public DateTime? Last { get; set; }
        public string? CaseNumbers { get; set; }
        public Guid[]? CaseIds { get; set; }
        public Guid[]? OrganizationIds { get; set; }
    }
}
