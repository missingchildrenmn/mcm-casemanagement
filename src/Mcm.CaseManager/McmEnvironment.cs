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

    /// <summary>
    /// The Feedback button shows while the app is being tested (development and test databases);
    /// saving feedback checks the database again (FeedbackDal).
    /// </summary>
    public bool TakesFeedback => DatabaseInfo.AllowsSyntheticData(Name);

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

/// <summary>
/// DOC-5: whether clamd answers. Degraded rather than unhealthy when it doesn't: the app works,
/// but uploads are refused until the scanner is back. Reports the result of the previous check
/// and starts the next one, so it never waits on the scanner (see ClamAvScanner.Answering).
/// </summary>
public sealed class MalwareScannerHealthCheck(Mcm.CaseManager.Dal.IMalwareScanner scanner) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (scanner is not Mcm.CaseManager.Dal.Postgres.ClamAvScanner clamAv)
            return Task.FromResult(HealthCheckResult.Healthy("Malware scanning is off"));
        var answering = clamAv.Answering;
        clamAv.RefreshAnswering();
        return Task.FromResult(answering switch
        {
            true => HealthCheckResult.Healthy(),
            false => HealthCheckResult.Degraded("The malware scanner doesn't answer: uploads are refused until it does"),
            null => HealthCheckResult.Degraded("The malware scanner hasn't been checked yet"),
        });
    }
}