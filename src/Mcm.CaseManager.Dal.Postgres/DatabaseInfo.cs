using Dapper;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// What kind of database this is, from the <c>mcm.environment</c> setting the bootstrap script
/// puts on the database (deploy/db/bootstrap.sql): development, test, pilot or production.
/// </summary>
public static class DatabaseInfo
{
    public const string Production = "production";

    public static async Task<string?> GetEnvironmentAsync(NpgsqlConnection connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var value = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT nullif(current_setting('mcm.environment', true), '')", cancellationToken: ct));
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
