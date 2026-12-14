using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class RecentDal(DbSessionFactory sessions) : IRecentDal
{
    public async Task<IReadOnlyList<RecentViewData>> ListRecentlyViewedAsync(int limit, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        // Only the user's own views; each record once, at its latest view; only records the user
        // may still see. The labels come from the records, not from the log.
        var rows = await s.Connection.QueryAsync<Row>(s.Command("""
            WITH views AS (
                SELECT l.record_type, r.id AS record_id, max(l.at) AS viewed_at
                  FROM audit.access_log l
                 CROSS JOIN LATERAL unnest(l.record_ids) AS r(id)
                 WHERE l.user_id = @userId AND l.action = 'view'
                   AND l.record_type IN ('person', 'inquiry')
                   AND l.at > now() - interval '30 days'
                 GROUP BY l.record_type, r.id
            )
            SELECT v.record_type AS "RecordType", v.record_id AS "RecordId",
                   CASE v.record_type
                       WHEN 'person' THEN (SELECT btrim(p.given_name || ' ' || p.family_name) FROM mcm.person p WHERE p.id = v.record_id)
                       ELSE (SELECT i.number || ' · ' || t.name FROM mcm.inquiry i JOIN mcm.inquiry_type t ON t.id = i.type_id WHERE i.id = v.record_id)
                   END AS "Label",
                   v.viewed_at AS "ViewedAt"
              FROM views v
             WHERE CASE v.record_type
                       WHEN 'person' THEN mcm.can_see_person(@userId, v.record_id)
                                          AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = v.record_id AND p.merged_into IS NULL)
                       ELSE mcm.can_see_inquiry(@userId, v.record_id)
                   END
             ORDER BY v.viewed_at DESC
             LIMIT @limit
            """, new { userId = s.UserId, limit }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new RecentViewData(r.RecordType, r.RecordId, r.Label ?? "(record)", InquiryDal.Utc(r.ViewedAt)))];
    }

    private sealed class Row
    {
        public string RecordType { get; set; } = string.Empty;
        public Guid RecordId { get; set; }
        public string? Label { get; set; }
        public DateTime ViewedAt { get; set; }
    }
}
