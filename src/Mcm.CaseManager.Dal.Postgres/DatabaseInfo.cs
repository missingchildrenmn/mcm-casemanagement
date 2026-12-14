using Dapper;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// What kind of database this is, from the <c>mcm.environment</c> setting the bootstrap script
/// puts on the database (deploy/db/bootstrap.sql), or on managed servers that refuse that setting,
/// from the table <c>public.mcm_environment</c> (deploy/db/bootstrap-managed.sql): development,
/// test, pilot or production.
/// </summary>
public static class DatabaseInfo
{
    public const string Production = "production";

    /// <summary>
    /// Reads the value stored on the database itself (ALTER DATABASE ... SET), not
    /// <c>current_setting</c>: a session can override a setting with SET or a connection string's
    /// <c>Options=-c ...</c>, and that must not turn a production database into a "test" one.
    /// Managed servers without a superuser (Azure Database for PostgreSQL) refuse to store a
    /// custom setting on a database; there the bootstrap writes it to the one-row table
    /// <c>public.mcm_environment</c> instead, owned by mcm_owner and only readable by mcm_app
    /// (deploy/db/bootstrap-managed.sql). The database setting wins when both exist.
    /// </summary>
    public static async Task<string?> GetEnvironmentAsync(NpgsqlConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var value = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            """
            SELECT nullif(substr(c, length('mcm.environment=') + 1), '')
              FROM pg_catalog.pg_db_role_setting s
              JOIN pg_catalog.pg_database d ON d.oid = s.setdatabase
             CROSS JOIN LATERAL unnest(s.setconfig) AS c
             WHERE d.datname = current_database()
               AND s.setrole = 0
               AND c LIKE 'mcm.environment=%'
            """, cancellationToken: ct));
        if (value is null && await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT CASE WHEN to_regclass('public.mcm_environment') IS NULL THEN false ELSE has_table_privilege('public.mcm_environment', 'SELECT') END", cancellationToken: ct)))
        {
            value = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT nullif(name, '') FROM public.mcm_environment", cancellationToken: ct));
        }
        return value?.Trim().ToLowerInvariant();
    }

    public static async Task<string?> GetEnvironmentAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await GetEnvironmentAsync(connection, ct);
    }

    /// <summary>True only for databases marked development or test.</summary>
    public static bool AllowsSyntheticData(string? environment)
        => environment is "development" or "test";
}
