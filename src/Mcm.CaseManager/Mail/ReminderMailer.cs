using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Npgsql;

namespace Mcm.CaseManager.Mail;

/// <summary>
/// Content-free reminder emails, checked every 15 minutes, as the system:
/// <list type="bullet">
/// <item>HOME-4: new unread alerts (at most one email an hour per person);</item>
/// <item>TASK-3 and TEAM-15: from 7 AM Minnesota time, once a day, tasks due today or overdue, and at
/// most once a week, certifications or screenings to renew (what each person's "My work" shows,
/// read under their own identity);</item>
/// <item>VOL-7: on the first of the month, "log your hours", if the Administrator turned it on.</item>
/// </list>
/// Only users with a notice email address get them. Logs counts only, never addresses or names.
/// </summary>
public sealed partial class ReminderMailer(
    NpgsqlDataSource dataSource, IMailSender mail, MailOptions options, TimeProvider time, ILogger<ReminderMailer> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeOnly DailyAt = new(7, 0);
    public static readonly TimeSpan AlertSpacing = TimeSpan.FromHours(1);
    public static readonly TimeSpan RenewalSpacing = TimeSpan.FromDays(7);

    /// <summary>Alerts older than this are left for "My work" only.</summary>
    public static readonly TimeSpan AlertWindow = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.IsConfigured)
        {
            LogOff(logger);
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(time.GetUtcNow(), stoppingToken);
            try
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One check at <paramref name="now"/>; returns how many emails were sent, or null if it failed.</summary>
    public async Task<int?> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            var system = new ReminderDal(new DbSessionFactory(dataSource, new FixedUserContext(null, null)));
            var settings = await system.GetSettingsAsync(ct);
            var sent = 0;
            if (settings.Alerts)
                sent += await AlertsAsync(system, now, ct);
            var local = TimeZoneInfo.ConvertTime(now, McmTime.Zone);
            if (TimeOnly.FromDateTime(local.DateTime) >= DailyAt)
            {
                var recipients = await system.ListRecipientsAsync(ct);
                var startOfDay = StartOfLocalDay(local);
                if (settings.TaskReminders)
                    sent += await DailyAsync(system, recipients, now, startOfDay, ct);
                if (settings.HoursReminder && local.Day == 1)
                    sent += await HoursAsync(system, recipients, now, startOfDay, ct);
            }
            if (sent > 0)
                LogSent(logger, sent);
            return sent;
        }
        // A failed check never stops the app; the next one tries again.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogFailed(logger, ex.GetType().Name);
            return null;
        }
    }

    private async Task<int> AlertsAsync(ReminderDal system, DateTimeOffset now, CancellationToken ct)
    {
        var sent = 0;
        foreach (var pending in await system.ListPendingAlertsAsync(now - AlertWindow, ct))
        {
            if (await system.LastSentAsync(pending.UserId, ReminderKinds.Alerts, ct) is { } last && now - last < AlertSpacing)
                continue;
            if (await TrySendAsync(pending.Email, MailTexts.AlertsSubject, MailTexts.Alerts(options.AppUrl), ct))
            {
                await system.RecordSentAsync(pending.UserId, [ReminderKinds.Alerts], pending.AlertIds, now, ct);
                sent++;
            }
        }
        return sent;
    }

    private async Task<int> DailyAsync(ReminderDal system, IReadOnlyList<ReminderRecipientData> recipients, DateTimeOffset now,
        DateTimeOffset startOfDay, CancellationToken ct)
    {
        var today = McmTime.LocalDate(now);
        var sent = 0;
        foreach (var r in recipients)
        {
            if (await system.LastSentAsync(r.UserId, ReminderKinds.Daily, ct) is { } last && last >= startOfDay)
                continue;
            // What their own "My work" shows, read as them.
            var asUser = new DbSessionFactory(dataSource, new FixedUserContext(r.UserId, null));
            var tasks = await new TaskDal(asUser).ListAsync(new TaskListCriteria(TaskListKind.MyOpen), ct);
            var tasksDue = tasks.Any(t => t.DueOn is { } due && due <= today);
            var renewals = false;
            if (!(await system.LastSentAsync(r.UserId, ReminderKinds.Renewals, ct) is { } lastRenewal && now - lastRenewal < RenewalSpacing))
                renewals = (await new TrainingDal(asUser).ListExpiringAsync(ct)).Count > 0
                    || (await new ScreeningDal(asUser).ListExpiringAsync(ct)).Count > 0;
            if (!tasksDue && !renewals)
                continue;
            if (await TrySendAsync(r.Email, MailTexts.DailySubject, MailTexts.Daily(tasksDue, renewals, options.AppUrl), ct))
            {
                await system.RecordSentAsync(r.UserId, renewals ? [ReminderKinds.Daily, ReminderKinds.Renewals] : [ReminderKinds.Daily], [], now, ct);
                sent++;
            }
        }
        return sent;
    }

    private async Task<int> HoursAsync(ReminderDal system, IReadOnlyList<ReminderRecipientData> recipients, DateTimeOffset now, DateTimeOffset startOfDay,
        CancellationToken ct)
    {
        var sent = 0;
        foreach (var r in recipients.Where(r => r.HasPerson))
        {
            if (await system.LastSentAsync(r.UserId, ReminderKinds.Hours, ct) is { } last && last >= startOfDay)
                continue;
            if (await TrySendAsync(r.Email, MailTexts.HoursSubject, MailTexts.Hours(options.AppUrl), ct))
            {
                await system.RecordSentAsync(r.UserId, [ReminderKinds.Hours], [], now, ct);
                sent++;
            }
        }
        return sent;
    }

    /// <summary>One message; a failure (a bad address, the server down) is logged and doesn't stop the others.</summary>
    private async Task<bool> TrySendAsync(string to, string subject, string body, CancellationToken ct)
    {
        try
        {
            await mail.SendAsync(to, subject, body, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogNotSent(logger, ex.GetType().Name);
            return false;
        }
    }

    private static DateTimeOffset StartOfLocalDay(DateTimeOffset local)
    {
        var midnight = local.Date;
        return new DateTimeOffset(midnight, McmTime.Zone.GetUtcOffset(midnight));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail is not configured (Mail:Host and Mail:From, or Mail:PickupDirectory); reminder emails are off.")]
    private static partial void LogOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reminder email wasn't sent ({Error}); it is tried again at the next check.")]
    private static partial void LogNotSent(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent {Count} reminder emails.")]
    private static partial void LogSent(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reminder emails failed ({Error}); the next check tries again.")]
    private static partial void LogFailed(ILogger logger, string error);
}
