using Mcm.CaseManager.Dal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// LINK-2's nightly run: repeats the match check over every person, so matches that build up over
/// time (a phone number added later to another record) are found too. Runs once a day at 2:30 AM
/// Minnesota time, as the system (no user), and its only output is possible-connection rows and
/// alerts to Directors. Logs counts only, never names.
/// </summary>
public sealed partial class NightlyMatchCheck(NpgsqlDataSource dataSource, TimeProvider time, ILogger<NightlyMatchCheck> logger)
    : BackgroundService
{
    private static readonly TimeOnly RunAt = new(2, 30);

    /// <summary>The next run after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now)
    {
        var today = McmTime.LocalDate(now);
        foreach (var day in new[] { today, today.AddDays(1) })
        {
            var local = day.ToDateTime(RunAt, DateTimeKind.Unspecified);
            // A time skipped by the spring clock change runs an hour later.
            if (McmTime.Zone.IsInvalidTime(local))
                local = local.AddHours(1);
            var at = new DateTimeOffset(local, McmTime.Zone.GetUtcOffset(local));
            if (at > now)
                return at;
        }
        throw new InvalidOperationException("No next run.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = NextRun(time.GetUtcNow()) - time.GetUtcNow();
            try
            {
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await RunOnceAsync(stoppingToken);
        }
    }

    /// <summary>One run; failures are logged and the next night tries again.</summary>
    public async Task<int?> RunOnceAsync(CancellationToken ct)
    {
        // A trace of its own: the run belongs to no request. (Clearing the current span here
        // changes nothing for the caller: an async method's changes don't flow back.)
        System.Diagnostics.Activity.Current = null;
        using var activity = McmTelemetry.Source.StartActivity("nightly match check");
        var started = time.GetTimestamp();
        try
        {
            var sessions = new DbSessionFactory(dataSource, new FixedUserContext(null, null));
            var dal = new MatchDal(sessions, new RelatedCaseDal(sessions));
            var raised = await dal.CheckAllAsync(ct);
            LogRun(logger, raised);
            activity?.SetTag(McmTelemetry.Tags.Count, raised);
            McmTelemetry.MatchCheckRaised.Add(raised);
            RecordDuration(started, McmTelemetry.Outcomes.Completed);
            return raised;
        }
        // Whatever goes wrong, one failed night never stops the app.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogFailed(logger, ex.GetType().Name);
            McmTelemetry.SetFailed(activity, ex);
            RecordDuration(started, McmTelemetry.Outcomes.Failed);
            return null;
        }
    }

    private void RecordDuration(long started, string outcome) =>
        McmTelemetry.MatchCheckDuration.Record(time.GetElapsedTime(started).TotalSeconds,
            new KeyValuePair<string, object?>(McmTelemetry.Tags.Outcome, outcome));

    [LoggerMessage(Level = LogLevel.Information, Message = "Nightly match check raised {Raised} possible connections.")]
    private static partial void LogRun(ILogger logger, int raised);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nightly match check failed ({Error}); it runs again tomorrow.")]
    private static partial void LogFailed(ILogger logger, string error);
}
