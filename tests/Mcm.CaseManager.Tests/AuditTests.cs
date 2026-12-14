using System.Text.Json;
using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Tests;

/// <summary>AUD-1 to AUD-3 and the audit rules in CLAUDE.md, against the real database.</summary>
[TestClass]
public sealed class AuditTests
{
    [TestMethod]
    public async Task ChangesAreLoggedWithUserAndRequest()
    {
        var actor = await TestData.CreateUserAsync("director");
        Guid settingId;
        Guid requestId;
        await using (var s = await TestDatabase.SessionsFor(actor).BeginAsync())
        {
            requestId = s.RequestId;
            settingId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.setting (name, value) VALUES (@name, 'a') RETURNING id",
                new { name = "test." + Guid.NewGuid().ToString("N") }));
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.setting SET value = 'b' WHERE id = @settingId", new { settingId }));
            await s.Connection.ExecuteAsync(s.Command("DELETE FROM mcm.setting WHERE id = @settingId", new { settingId }));
            await s.CommitAsync();
        }

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entries = (await connection.QueryAsync<(string Operation, Guid? UserId, Guid? RequestId, string DbLogin, string? OldValues, string? NewValues)>(
            """
            SELECT operation, user_id, request_id, db_login, old_values::text, new_values::text
              FROM audit.change_log WHERE table_name = 'mcm.setting' AND record_id = @settingId ORDER BY id
            """, new { settingId })).ToList();

        CollectionAssert.AreEqual(new[] { "insert", "update", "delete" }, entries.Select(e => e.Operation).ToArray());
        Assert.IsTrue(entries.All(e => e.UserId == actor && e.RequestId == requestId && e.DbLogin == "mcm_app"));

        // An update records only what changed (plus the row stamps the database refreshed).
        using var updatedNew = JsonDocument.Parse(entries[1].NewValues!);
        Assert.AreEqual("b", updatedNew.RootElement.GetProperty("value").GetString());
        Assert.IsFalse(updatedNew.RootElement.TryGetProperty("name", out _));
        using var updatedOld = JsonDocument.Parse(entries[1].OldValues!);
        Assert.AreEqual("a", updatedOld.RootElement.GetProperty("value").GetString());
    }

    [TestMethod]
    public async Task RowStampsComeFromTheTransactionsUser()
    {
        var actor = await TestData.CreateUserAsync("director");
        await using var s = await TestDatabase.SessionsFor(actor).BeginAsync();
        var row = await s.Connection.QuerySingleAsync<(Guid? CreatedBy, Guid? UpdatedBy)>(s.Command(
            "INSERT INTO mcm.setting (name, value) VALUES (@name, 'x') RETURNING created_by, updated_by",
            new { name = "test." + Guid.NewGuid().ToString("N") }));
        await s.CommitAsync();
        Assert.AreEqual(actor, row.CreatedBy);
        Assert.AreEqual(actor, row.UpdatedBy);
    }

    [TestMethod]
    public async Task ExcludedColumnsAreNeverCopiedIntoTheLog()
    {
        Guid keyId;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            keyId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.data_protection_key (friendly_name, xml) VALUES ('test', '<key>secret-material</key>') RETURNING id"));
            await s.CommitAsync();
        }

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var logged = await connection.ExecuteScalarAsync<string>(
            "SELECT new_values::text FROM audit.change_log WHERE record_id = @keyId", new { keyId });
        Assert.DoesNotContain("secret-material", logged!);
        Assert.Contains("not logged", logged!);
    }

    [TestMethod]
    [DataRow("INSERT INTO audit.change_log (id, at, txid, table_name, operation, db_login, prev_hash, hash) VALUES (-1, now(), 0, 'x', 'insert', 'x', '\\x00', '\\x00')")]
    [DataRow("UPDATE audit.change_log SET table_name = 'tampered'")]
    [DataRow("DELETE FROM audit.change_log")]
    [DataRow("UPDATE audit.access_log SET detail = 'tampered'")]
    [DataRow("DELETE FROM audit.access_log")]
    [DataRow("UPDATE audit.chain_head SET last_id = 0")]
    [DataRow("ALTER TABLE mcm.setting DISABLE TRIGGER zz_audit_change")]
    [DataRow("DROP TRIGGER zz_audit_change ON mcm.setting")]
    [DataRow("TRUNCATE mcm.setting")]
    public async Task TheApplicationLoginCantTamperWithTheAudit(string sql)
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(sql));
        Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState, ex.MessageText);
    }

    [TestMethod]
    public async Task TruncateIsBlockedEvenForTheOwner()
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        await using var tx = await connection.BeginTransactionAsync();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync("TRUNCATE mcm.setting", transaction: tx));
        Assert.Contains("TRUNCATE is not allowed", ex.MessageText);
    }

    [TestMethod]
    public async Task BothChainsAreIntact()
    {
        var actor = await TestData.CreateUserAsync("director");
        await TestDatabase.DalFor(actor, "s1").Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, "case", [Guid.NewGuid()]));

        var audit = TestDatabase.DalFor(actor).Audit;
        var change = await audit.VerifyChainAsync("change");
        var access = await audit.VerifyChainAsync("access");
        Assert.IsTrue(change.IsIntact, change.Problem);
        Assert.IsTrue(access.IsIntact, access.Problem);
        Assert.IsGreaterThan(0L, change.EntriesChecked);
        Assert.IsGreaterThan(0L, access.EntriesChecked);
    }

    /// <summary>AUD-3: altering, removing or reordering entries is detected.</summary>
    [TestMethod]
    [DataRow("UPDATE audit.change_log SET new_values = '{\"value\": \"forged\"}' WHERE id = 3", "content does not match")]
    [DataRow("DELETE FROM audit.change_log WHERE id = 2", "missing entry")]
    [DataRow("DELETE FROM audit.change_log WHERE id = (SELECT max(id) FROM audit.change_log)", "missing at the end")]
    [DataRow("UPDATE audit.change_log SET prev_hash = sha256('x'::bytea), hash = sha256('y'::bytea) WHERE id = 3", "link")]
    public async Task TamperingIsDetected(string tamper, string expectedProblem)
    {
        await TestData.CreateUserAsync("director"); // make sure the chain has a few entries

        // As a superuser, inside a transaction that is rolled back, so other tests see an intact chain.
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.SuperuserConnectionString);
        await using var tx = await connection.BeginTransactionAsync();
        await connection.ExecuteAsync(tamper, transaction: tx);
        var result = await connection.QuerySingleAsync<(long Checked, long? Broken, string? Problem)>(
            "SELECT entries_checked, first_broken_id, problem FROM audit.verify_chain('change')", transaction: tx);
        await tx.RollbackAsync();

        Assert.IsNotNull(result.Broken, "tampering wasn't detected");
        Assert.Contains(expectedProblem, result.Problem!);
    }

    [TestMethod]
    public async Task AccessLogEntriesCarryUserSessionAndRequest()
    {
        var actor = await TestData.CreateUserAsync("case_worker");
        var record = Guid.NewGuid();
        Guid request;
        var sessions = new Mcm.CaseManager.Dal.Postgres.DbSessionFactory(TestDatabase.AppDataSource, new FixedUserContext(actor, "session-42"));
        await using (var s = await sessions.BeginAsync())
        {
            request = s.RequestId;
            await new Mcm.CaseManager.Dal.Postgres.AuditDal(sessions, new FixedUserContext(actor, "session-42"), TestDatabase.AppDataSource)
                .WriteAccessAsync(new AccessLogEntry(AccessAction.View, "case", [record], CaseId: record));
            await s.CommitAsync();
        }

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var entry = await connection.QuerySingleAsync<(Guid UserId, string SessionId, Guid RequestId, string Action, Guid CaseId)>(
            "SELECT user_id, session_id, request_id, action, case_id FROM audit.access_log WHERE @record = ANY(record_ids)",
            new { record });
        Assert.AreEqual(actor, entry.UserId);
        Assert.AreEqual("session-42", entry.SessionId);
        Assert.AreEqual(request, entry.RequestId);
        Assert.AreEqual("view", entry.Action);
        Assert.AreEqual(record, entry.CaseId);
    }

    /// <summary>
    /// The access log is written on its own connection: an entry stays when the business
    /// transaction it was written in is rolled back, and still carries that transaction's request id.
    /// </summary>
    [TestMethod]
    public async Task AccessEntriesSurviveARollback()
    {
        var actor = await TestData.CreateUserAsync("case_worker");
        var record = Guid.NewGuid();
        Guid request;
        var context = new FixedUserContext(actor, "session-rb");
        var sessions = new Mcm.CaseManager.Dal.Postgres.DbSessionFactory(TestDatabase.AppDataSource, context);
        await using (var s = await sessions.BeginAsync())
        {
            request = s.RequestId;
            await new Mcm.CaseManager.Dal.Postgres.AuditDal(sessions, context, TestDatabase.AppDataSource)
                .WriteAccessAsync(new AccessLogEntry(AccessAction.View, "case", [record]));
            // not committed: disposing rolls the business transaction back
        }

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        var requests = (await connection.QueryAsync<Guid>(
            "SELECT request_id FROM audit.access_log WHERE @record = ANY(record_ids)", new { record })).ToList();
        Assert.HasCount(1, requests);
        Assert.AreEqual(request, requests[0]);
    }

    /// <summary>
    /// A business transaction that has changed rows holds the change log's chain head until it
    /// commits; writing an access entry from inside it (on the other connection) must not wait for it.
    /// </summary>
    [TestMethod]
    public async Task AnAccessEntryAfterChangesDoesNotWaitForTheTransaction()
    {
        var actor = await TestData.CreateUserAsync("director");
        var context = new FixedUserContext(actor, null);
        var sessions = new Mcm.CaseManager.Dal.Postgres.DbSessionFactory(TestDatabase.AppDataSource, context);
        await using var s = await sessions.BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "INSERT INTO mcm.setting (name, value) VALUES (@name, 'a')", new { name = "test." + Guid.NewGuid().ToString("N") }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await new Mcm.CaseManager.Dal.Postgres.AuditDal(sessions, context, TestDatabase.AppDataSource)
            .WriteAccessAsync(new AccessLogEntry(AccessAction.View, "setting", [Guid.NewGuid()]), timeout.Token);
        await s.CommitAsync();
    }
}