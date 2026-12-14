using Dapper;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// One PostgreSQL 18 container for the test run, bootstrapped with deploy/db/bootstrap.sql and
/// migrated, exactly as a real database is. Tests connect as the application's login (mcm_app)
/// unless they need the owner or a superuser to prove something.
/// </summary>
[TestClass]
public static class TestDatabase
{
    public const string OwnerPassword = "owner-test-password";
    public const string AppPassword = "app-test-password";

    private static PostgreSqlContainer? container;

    public static string SuperuserConnectionString { get; private set; } = string.Empty;
    public static string OwnerConnectionString { get; private set; } = string.Empty;
    public static string AppConnectionString { get; private set; } = string.Empty;
    public static NpgsqlDataSource AppDataSource { get; private set; } = null!;

    [AssemblyInitialize]
    public static async Task InitializeAsync(TestContext context)
    {
        _ = context;
        container = new PostgreSqlBuilder("postgres:18")
            .WithDatabase("postgres")
            .WithUsername("postgres")
            .WithPassword("postgres-test-password")
            .Build();
        await container.StartAsync();

        var admin = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = "postgres" };
        await BootstrapAsync(admin.ConnectionString, "mcm", "test", createRoles: true);

        SuperuserConnectionString = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = "mcm" }.ConnectionString;
        OwnerConnectionString = ConnectionStringFor("mcm", "mcm_owner", OwnerPassword);
        AppConnectionString = ConnectionStringFor("mcm", "mcm_app", AppPassword);

        await new MigrationRunner(OwnerConnectionString, NullLogger<MigrationRunner>.Instance).RunAsync();
        AppDataSource = NpgsqlDataSource.Create(AppConnectionString);
    }

    [AssemblyCleanup]
    public static async Task CleanupAsync()
    {
        if (AppDataSource is not null)
            await AppDataSource.DisposeAsync();
        if (container is not null)
            await container.DisposeAsync();
    }

    public static string ConnectionStringFor(string database, string user, string password)
        => new NpgsqlConnectionStringBuilder(container!.GetConnectionString())
        {
            Database = database,
            Username = user,
            Password = password,
            Pooling = true,
        }.ConnectionString;

    /// <summary>
    /// Runs deploy/db/bootstrap.sql one statement at a time (CREATE DATABASE can't run in a
    /// transaction), with psql's variables filled in. Roles are created only once per server.
    /// </summary>
    public static async Task BootstrapAsync(string adminConnectionString, string database, string environment, bool createRoles)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "bootstrap.sql"));
        var statements = string.Join('\n', script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
                .Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)
                               && !line.TrimStart().StartsWith('\\')))
            .Replace(":'owner_password'", $"'{OwnerPassword}'", StringComparison.Ordinal)
            .Replace(":'app_password'", $"'{AppPassword}'", StringComparison.Ordinal)
            .Replace(":'environment'", $"'{environment}'", StringComparison.Ordinal)
            .Replace("DATABASE mcm", $"DATABASE {database}", StringComparison.Ordinal)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        foreach (var statement in statements)
        {
            if (!createRoles && (statement.StartsWith("CREATE ROLE", StringComparison.Ordinal)
                                 || statement.StartsWith("GRANT mcm_audit", StringComparison.Ordinal)))
                continue;
            await connection.ExecuteAsync(statement);
        }
    }

    public static string AdminConnectionString =>
        new NpgsqlConnectionStringBuilder(container!.GetConnectionString()) { Database = "postgres" }.ConnectionString;

    /// <summary>Data-layer objects acting as the given user on the application's login.</summary>
    public static PostgresDal DalFor(Guid? userId, string? sessionId = null)
        => new(AppDataSource, new FixedUserContext(userId, sessionId));

    public static DbSessionFactory SessionsFor(Guid? userId)
        => new(AppDataSource, new FixedUserContext(userId, null));

    public static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }
}
