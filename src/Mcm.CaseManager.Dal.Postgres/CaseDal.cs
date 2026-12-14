using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Every query filters with <c>mcm.can_see_case</c> for the session's user, so a case the user
/// may not see is never read from the database (CASE-8, SEC-2).
/// </summary>
public sealed class CaseDal(DbSessionFactory sessions) : ICaseDal
{
    private const string SummarySql = """
        SELECT c.id AS "Id",
               c.number AS "Number",
               c.status AS "Status",
               c.opened_at AS "OpenedAt",
               c.closed_at AS "ClosedAt",
               (SELECT u.display_name
                  FROM mcm.case_assignment a
                  JOIN mcm.app_user u ON u.id = a.user_id
                 WHERE a.case_id = c.id AND a.is_lead AND a.ended_at IS NULL) AS "LeadDisplayName",
               mcm.can_edit_case(@userId, c.id) AS "CanEdit"
          FROM mcm.case_file c
         WHERE mcm.can_see_case(@userId, c.id)
        """;

    public async Task<IReadOnlyList<CaseSummaryData>> ListVisibleAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<CaseRow>(s.Command(
            SummarySql + " ORDER BY c.opened_at DESC", new { userId = s.UserId }, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    public async Task<CaseSummaryData?> GetVisibleAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<CaseRow>(s.Command(
            SummarySql + " AND c.id = @caseId", new { userId = s.UserId, caseId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    private sealed class CaseRow
    {
        public Guid Id { get; set; }
        public string Number { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime OpenedAt { get; set; }
        public DateTime? ClosedAt { get; set; }
        public string? LeadDisplayName { get; set; }
        public bool CanEdit { get; set; }

        public CaseSummaryData ToData() => new(
            Id, Number, Status,
            new DateTimeOffset(DateTime.SpecifyKind(OpenedAt, DateTimeKind.Utc)),
            ClosedAt is { } closed ? new DateTimeOffset(DateTime.SpecifyKind(closed, DateTimeKind.Utc)) : null,
            LeadDisplayName, CanEdit);
    }
}
