using Dapper;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mcm.CaseManager.Tests;

[TestClass]
public sealed class MigrationTests
{
    [TestMethod]
    public async Task AllMigrationsAreApplied()
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        var applied = (await connection.QueryAsync<int>("SELECT version FROM migration.applied ORDER BY version")).ToList();
        CollectionAssert.AreEqual(MigrationRunner.LoadMigrations().Select(m => m.Version).ToList(), applied);
    }

    [TestMethod]
    public async Task RunningMigrationsAgainChangesNothing()
    {
        var count = await new MigrationRunner(TestDatabase.OwnerConnectionString, NullLogger<MigrationRunner>.Instance).RunAsync();
        Assert.AreEqual(0, count);
    }

    /// <summary>AUD-1: no table can be written without the change log seeing it.</summary>
    [TestMethod]
    public async Task EveryApplicationTableHasTheAuditAndRowStampTriggers()
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        var missing = (await connection.QueryAsync<string>("""
            SELECT c.relname || ' lacks ' || t.name
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             CROSS JOIN (VALUES ('zz_audit_change'), ('zz_audit_no_truncate'), ('aa_row_stamps')) AS t(name)
             WHERE n.nspname = 'mcm' AND c.relkind IN ('r', 'p')
               AND NOT EXISTS (SELECT 1 FROM pg_trigger g
                                WHERE g.tgrelid = c.oid AND g.tgname = t.name AND g.tgenabled <> 'D')
            """)).ToList();
        Assert.IsEmpty(missing, string.Join("; ", missing));

        var tableCount = await connection.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname = 'mcm' AND c.relkind = 'r'
            """);
        Assert.IsGreaterThanOrEqualTo(6L, tableCount);
    }

    [TestMethod]
    public async Task TheApplicationLoginOwnsNothing()
    {
        await using var connection = await TestDatabase.OpenAsync(TestDatabase.OwnerConnectionString);
        var owned = await connection.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname IN ('mcm', 'audit') AND pg_get_userbyid(c.relowner) = 'mcm_app'
            """);
        Assert.AreEqual(0L, owned);

        var auditOwner = await connection.ExecuteScalarAsync<string>(
            "SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = 'audit'");
        Assert.AreEqual("mcm_audit", auditOwner);
    }
}
