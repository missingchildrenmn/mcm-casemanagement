using Mcm.CaseManager.Dal.Postgres;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Mcm.CaseManager;

/// <summary>
/// What kind of database the app is connected to (deploy/db/bootstrap.sql), read once at
/// startup. Anything other than production shows a "synthetic data only" banner, and the
/// development sign-in works only on development and test databases.
/// </summary>
public sealed class McmEnvironment(NpgsqlDataSource dataSource, IConfiguration configuration)
{
    public string Name { get; private set; } = "unknown";

    public bool IsProduction => Name == DatabaseInfo.Production;

    public bool DevSignInEnabled { get; private set; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Name = await DatabaseInfo.GetEnvironmentAsync(dataSource, ct) ?? "unknown";
        DevSignInEnabled = configuration.GetValue("DevSignIn:Enabled", false)
            && DatabaseInfo.AllowsSyntheticData(Name);
    }
}

public sealed class DatabaseHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (NpgsqlException ex)
        {
            return HealthCheckResult.Unhealthy("Database unreachable", ex);
        }
    }
}
