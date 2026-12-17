using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Applies the numbered SQL migrations embedded in this assembly, in order, each in its own
/// transaction. Runs at startup on the migration login (mcm_owner), never on the application's
/// login. Safe to run again: applied migrations are skipped, and a changed migration that was
/// already applied stops startup instead of being silently ignored.
/// </summary>
public sealed class MigrationRunner(string connectionString, ILogger<MigrationRunner> logger)
{
    private const long LockKey = 0x4D434D5F4D494752; // "MCM_MIGR"

    public static IReadOnlyList<Migration> LoadMigrations()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        var migrations = new List<Migration>();
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith("migrations/", StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            var fileName = name["migrations/".Length..];
            var version = int.Parse(fileName[..4], System.Globalization.CultureInfo.InvariantCulture);
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sql = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            migrations.Add(new Migration(version, fileName, sql,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)))));
        }

        if (migrations.Select(m => m.Version).Distinct().Count() != migrations.Count)
            throw new InvalidOperationException("Two migrations have the same number.");
        return migrations;
    }

    /// <summary>Applies the migrations not yet applied; returns how many. Timed as "mcm.migration.duration".</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        using var activity = McmTelemetry.Source.StartActivity("database migrations");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = McmTelemetry.Outcomes.Failed;
        try
        {
            var count = await ApplyAsync(ct);
            outcome = McmTelemetry.Outcomes.Completed;
            activity?.SetTag(McmTelemetry.Tags.Count, count);
            return count;
        }
        catch (Exception ex)
        {
            McmTelemetry.SetFailed(activity, ex);
            throw;
        }
        finally
        {
            McmTelemetry.MigrationDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>(McmTelemetry.Tags.Outcome, outcome));
        }
    }

    private async Task<int> ApplyAsync(CancellationToken ct)
    {
        var migrations = LoadMigrations();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_lock(@key)", new { key = LockKey }, cancellationToken: ct));
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                CREATE SCHEMA IF NOT EXISTS migration;
                CREATE TABLE IF NOT EXISTS migration.applied (
                    version     integer PRIMARY KEY,
                    name        text NOT NULL,
                    checksum    text NOT NULL,
                    applied_at  timestamptz NOT NULL DEFAULT now()
                );
                """, cancellationToken: ct));

            var applied = (await connection.QueryAsync<(int Version, string Checksum)>(
                    new CommandDefinition("SELECT version, checksum FROM migration.applied", cancellationToken: ct)))
                .ToDictionary(r => r.Version, r => r.Checksum);

            var count = 0;
            foreach (var migration in migrations)
            {
                if (applied.TryGetValue(migration.Version, out var checksum))
                {
                    if (checksum != migration.Checksum)
                        throw new InvalidOperationException(
                            $"Migration {migration.Name} was changed after it was applied. Add a new migration instead.");
                    continue;
                }

                logger.LogInformation("Applying migration {Migration}", migration.Name);
                await using var tx = await connection.BeginTransactionAsync(ct);
                await connection.ExecuteAsync(new CommandDefinition(migration.Sql, transaction: tx, cancellationToken: ct));
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO migration.applied (version, name, checksum) VALUES (@Version, @Name, @Checksum)",
                    migration, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                count++;
            }

            return count;
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_unlock(@key)", new { key = LockKey }, cancellationToken: CancellationToken.None));
        }
    }
}

public sealed record Migration(int Version, string Name, string Sql, string Checksum);
