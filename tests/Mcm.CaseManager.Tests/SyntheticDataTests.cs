using Dapper;
using Mcm.CaseManager.Dal.Postgres;
using Mcm.CaseManager.SyntheticData;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Mcm.CaseManager.Tests;

/// <summary>AI-4: synthetic data only, and never into a production database.</summary>
[TestClass]
public sealed class SyntheticDataTests
{
    [TestMethod]
    [DataRow("production")]
    [DataRow("pilot")]
    [DataRow("")]
    public async Task TheGeneratorRefusesDatabasesNotMarkedDevelopmentOrTest(string environment)
    {
        var database = "mcm_env_" + Guid.NewGuid().ToString("N")[..8];
        await TestDatabase.BootstrapAsync(TestDatabase.AdminConnectionString, database, environment, createRoles: false);

        // Overriding the setting for the session doesn't change what the database is marked.
        var connectionString = new NpgsqlConnectionStringBuilder(
            TestDatabase.ConnectionStringFor(database, "mcm_app", TestDatabase.AppPassword))
        {
            Options = "-c mcm.environment=test",
        }.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        Assert.IsFalse(DatabaseInfo.AllowsSyntheticData(await DatabaseInfo.GetEnvironmentAsync(dataSource)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new SyntheticDataGenerator(dataSource).RunAsync());
        Assert.Contains("Refusing", ex.Message);
    }

    /// <summary>
    /// Managed servers (Azure) refuse a custom database setting, so bootstrap-managed.sql keeps the
    /// environment in public.mcm_environment; the database setting still wins when there is one.
    /// </summary>
    [TestMethod]
    public async Task TheEnvironmentComesFromTheTableWhenTheDatabaseHasNoSetting()
    {
        var database = "mcm_tbl_" + Guid.NewGuid().ToString("N")[..8];
        await TestDatabase.BootstrapAsync(TestDatabase.AdminConnectionString, database, "production", createRoles: false);
        var appConnection = TestDatabase.ConnectionStringFor(database, "mcm_app", TestDatabase.AppPassword);

        await using (var admin = new NpgsqlConnection(TestDatabase.AdminConnectionString))
        {
            await admin.OpenAsync();
            await admin.ExecuteAsync($"ALTER DATABASE {database} RESET mcm.environment");
        }
        await using (var dataSource = NpgsqlDataSource.Create(appConnection))
            Assert.IsNull(await DatabaseInfo.GetEnvironmentAsync(dataSource));

        await using (var owner = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(TestDatabase.AdminConnectionString) { Database = database }.ConnectionString))
        {
            await owner.OpenAsync();
            await owner.ExecuteAsync("""
                SET ROLE mcm_owner;
                CREATE TABLE public.mcm_environment (
                    one  boolean PRIMARY KEY DEFAULT true CHECK (one),
                    name text NOT NULL CHECK (name IN ('development', 'test', 'pilot', 'production')));
                INSERT INTO public.mcm_environment (name) VALUES ('test');
                REVOKE ALL ON public.mcm_environment FROM PUBLIC;
                GRANT SELECT ON public.mcm_environment TO mcm_app;
                RESET ROLE;
                """);
        }
        await using (var dataSource = NpgsqlDataSource.Create(appConnection))
        {
            Assert.AreEqual("test", await DatabaseInfo.GetEnvironmentAsync(dataSource));
            // The application's login can read it but not change it.
            await using var connection = await dataSource.OpenConnectionAsync();
            await Assert.ThrowsAsync<PostgresException>(() =>
                connection.ExecuteAsync("UPDATE public.mcm_environment SET name = 'production'"));
        }

        await using (var admin = new NpgsqlConnection(TestDatabase.AdminConnectionString))
        {
            await admin.OpenAsync();
            await admin.ExecuteAsync($"ALTER DATABASE {database} SET mcm.environment = 'pilot'");
        }
        await using (var dataSource = NpgsqlDataSource.Create(appConnection))
            Assert.AreEqual("pilot", await DatabaseInfo.GetEnvironmentAsync(dataSource));
    }

    [TestMethod]
    public async Task TheGeneratorFillsAnEmptyTestDatabaseOnce()
    {
        var database = "mcm_gen_" + Guid.NewGuid().ToString("N")[..8];
        await TestDatabase.BootstrapAsync(TestDatabase.AdminConnectionString, database, "test", createRoles: false);
        await new MigrationRunner(TestDatabase.ConnectionStringFor(database, "mcm_owner", TestDatabase.OwnerPassword),
            NullLogger<MigrationRunner>.Instance).RunAsync();

        await using var dataSource = NpgsqlDataSource.Create(
            TestDatabase.ConnectionStringFor(database, "mcm_app", TestDatabase.AppPassword));
        var generator = new SyntheticDataGenerator(dataSource);

        var first = await generator.RunAsync();
        var second = await generator.RunAsync();

        Assert.AreEqual(7, first.Users);
        Assert.AreEqual(12, first.Cases);
        Assert.AreEqual(64, first.People);
        Assert.AreEqual(40, first.Inquiries);
        Assert.IsGreaterThan(0, first.Activities);
        Assert.IsGreaterThan(0, first.Tasks);
        Assert.AreEqual(6, first.Files);
        Assert.AreEqual(0, second.Users);
        Assert.AreEqual(0, second.People);
        Assert.AreEqual(0, second.Inquiries);
        Assert.AreEqual(0, second.Tasks);
        Assert.AreEqual(0, second.Tags);
        Assert.IsGreaterThan(0, first.Relationships);
        Assert.AreEqual(1, first.DoNotDisclose);
        Assert.IsGreaterThan(0, first.TimeEntries);
        Assert.AreEqual(2, first.Peps);
        Assert.IsTrue(second.AddedNothing);

        await using var connection = await dataSource.OpenConnectionAsync();
        var leads = await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM mcm.case_assignment WHERE is_lead AND ended_at IS NULL");
        Assert.AreEqual(12L, leads);
        var numbers = (await connection.QueryAsync<string>("SELECT number FROM mcm.case_file")).ToList();
        Assert.IsTrue(numbers.All(n => System.Text.RegularExpressions.Regex.IsMatch(n, @"^\d{2}-\d{4}-\d{2}$")), string.Join(", ", numbers));

        // The PEP turned up on a second case: the database linked the file and alerted the case team.
        Assert.AreEqual(1L, await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM mcm.pep WHERE closed_at IS NULL"));
        Assert.IsGreaterThan(0L, await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM mcm.pep_link"));
        Assert.IsGreaterThan(0L, await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM mcm.alert WHERE kind = 'pep_linked'"));
        // Every case has the standard opening tasks (CASE-10), open on open cases and done on closed ones.
        Assert.AreEqual(0L, await connection.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM mcm.case_file c
             WHERE NOT EXISTS (SELECT 1 FROM mcm.task t WHERE t.case_id = c.id AND t.template_id IS NOT NULL
                                  AND (t.status = 'open') = (c.status = 'open'))
            """));
        // Both audit chains still check out.
        Assert.AreEqual(0L, await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM (SELECT problem FROM audit.verify_chain('change') UNION ALL SELECT problem FROM audit.verify_chain('access')) x WHERE problem IS NOT NULL"));
    }
}
