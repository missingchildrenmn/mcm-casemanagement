using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class AuditDal(DbSessionFactory sessions, IUserContext userContext) : IAuditDal
{
    public async Task WriteAccessAsync(AccessLogEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var s = await sessions.BeginAsync(ct);
        await s.Connection.ExecuteAsync(s.Command(
            "SELECT audit.write_access(@user, @request, @session, @action, @recordType, @recordIds, @caseId, @detail)",
            new
            {
                user = entry.UserId ?? userContext.UserId,
                request = s.RequestId,
                session = entry.SessionId ?? userContext.SessionId,
                action = entry.Action,
                recordType = entry.RecordType,
                recordIds = entry.RecordIds?.ToArray(),
                caseId = entry.CaseId,
                detail = entry.Detail,
            }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<ChainCheckResult> VerifyChainAsync(string chain, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleAsync<ChainRow>(s.Command(
            """
            SELECT entries_checked AS "EntriesChecked", first_broken_id AS "FirstBrokenId", problem AS "Problem"
              FROM audit.verify_chain(@chain)
            """, new { chain }, ct));
        await s.CommitAsync(ct);
        return new ChainCheckResult(chain, row.EntriesChecked, row.FirstBrokenId, row.Problem);
    }

    private sealed class ChainRow
    {
        public long EntriesChecked { get; set; }
        public long? FirstBrokenId { get; set; }
        public string? Problem { get; set; }
    }
}
