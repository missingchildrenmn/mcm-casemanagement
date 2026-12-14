using Dapper;
using Mcm.CaseManager.Dal;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// The access log is written on its own connection from the keyed <see cref="McmDataSources.Audit"/>
/// data source and committed at once, never inside the business transaction: an entry stays
/// even when the work it records is rolled back. (The change log is different: its triggers run
/// in the business transaction, so it records exactly what was committed.)
/// </summary>
public sealed class AuditDal(
    DbSessionFactory sessions,
    IUserContext userContext,
    [FromKeyedServices(McmDataSources.Audit)] NpgsqlDataSource auditDataSource) : IAuditDal
{
    public async Task WriteAccessAsync(AccessLogEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await using var connection = await auditDataSource.OpenConnectionAsync(ct);
        // One statement, so its own transaction: committed when it returns.
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT audit.write_access(@user, @request, @session, @action, @recordType, @recordIds, @caseId, @detail)",
            new
            {
                user = entry.UserId ?? userContext.UserId,
                request = sessions.AmbientRequestId ?? Guid.CreateVersion7(),
                session = entry.SessionId ?? userContext.SessionId,
                action = entry.Action,
                recordType = entry.RecordType,
                recordIds = entry.RecordIds?.ToArray(),
                caseId = entry.CaseId,
                detail = entry.Detail,
            }, cancellationToken: ct));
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

/// <summary>Keys of the data sources registered by <see cref="ServiceCollectionExtensions.AddMcmPostgres"/>.</summary>
public static class McmDataSources
{
    /// <summary>
    /// The access log's own pool, so its writes never share the business transaction's
    /// connection. Same login as the application for now; it can become an audit-only login
    /// that may run nothing but <c>audit.write_access</c>.
    /// </summary>
    public const string Audit = "audit";
}
