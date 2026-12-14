using System.Collections.Concurrent;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Npgsql;

namespace Mcm.CaseManager.Mail;

/// <summary>
/// Content-free reminder emails, checked every 15 minutes, as the system:
/// <list type="bullet">
/// <item>HOME-4: new unread alerts, between 7 AM and 9 PM Minnesota time, at most one email an hour per person;</item>
/// <item>TASK-3 and TEAM-15: from 7 AM, once a day, tasks due today or overdue, and at most once a
/// week, certifications or screenings to renew (what each person's "My work" shows, read under
/// their own identity);</item>
/// <item>VOL-7: once a month, from the first, "log your hours", if the Administrator turned it on.</item>
/// </list>
/// Only users with a notice email address get them. One person's failure never stops the others;
/// an address that fails is tried again an hour later. Logs counts only, never addresses or names.
/// </summary>
public sealed partial class ReminderMailer(
    NpgsqlDataSource dataSource, IMailSender mail, MailOptions options, TimeProvider time, ILogger<ReminderMailer> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeOnly DayStarts = new(7, 0);

    /// <summary>Alert emails wait for the morning after this.</summary>
    public static readonly TimeOnly DayEnds = new(21, 0);
    public static readonly TimeSpan AlertSpacing = TimeSpan.FromHours(1);
    public const int RenewalDays = 7;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>Alerts older than this are left for "My work" only.</summary>
    public static readonly TimeSpan AlertWindow = TimeSpan.FromDays(7);

    /// <summary>An address whose last send failed, and when to try it again.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> retryAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A reminder that went out but couldn't be recorded: not sent again for a day.</summary>
    private readonly ConcurrentDictionary<(Guid User, string Kind), DateTimeOffset> unrecorded = new();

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

    /// <summary>
    /// One check at <paramref name="now"/>; returns how many emails were sent, or null if it
    /// failed. <paramref name="onlyUsers"/> limits it to some users (tests).
    /// </summary>
    public async Task<int?> RunOnceAsync(DateTimeOffset now, CancellationToken ct, IReadOnlySet<Guid>? onlyUsers = null)
    {
        try
        {
            var system = new ReminderDal(new DbSessionFactory(dataSource, new FixedUserContext(null, null)));
            var settings = await system.GetSettingsAsync(ct);
            var local = TimeZoneInfo.ConvertTime(now, McmTime.Zone);
            var timeOfDay = TimeOnly.FromDateTime(local.DateTime);
            if (timeOfDay < DayStarts)
                return 0;
            var sent = 0;
            if (settings.Alerts && timeOfDay < DayEnds)
                sent += await AlertsAsync(system, now, onlyUsers, ct);
            var recipients = (await system.ListRecipientsAsync(ct)).Where(r => onlyUsers is null || onlyUsers.Contains(r.UserId)).ToList();
            if (settings.TaskReminders)
                sent += await DailyAsync(system, recipients, now, ct);
            if (settings.HoursReminder)
                sent += await HoursAsync(system, recipients, now, ct);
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

    private async Task<int> AlertsAsync(ReminderDal system, DateTimeOffset now, IReadOnlySet<Guid>? onlyUsers, CancellationToken ct)
    {
        var sent = 0;
        foreach (var pending in await system.ListPendingAlertsAsync(now - AlertWindow, ct))
        {
            if (onlyUsers is not null && !onlyUsers.Contains(pending.UserId))
                continue;
            sent += await ForOneAsync(async () =>
            {
                if (await system.LastSentAsync(pending.UserId, ReminderKinds.Alerts, ct) is { } last && now - last < AlertSpacing)
                    return false;
                return await DeliverAsync(system, pending.UserId, pending.Email, MailTexts.AlertsSubject, MailTexts.Alerts(options.AppUrl),
                    [ReminderKinds.Alerts], pending.AlertIds, now, ct);
            });
        }
        return sent;
    }

    private async Task<int> DailyAsync(ReminderDal system, IReadOnlyList<ReminderRecipientData> recipients, DateTimeOffset now, CancellationToken ct)
    {
        var today = McmTime.LocalDate(now);
        var sent = 0;
        foreach (var r in recipients)
        {
            sent += await ForOneAsync(async () =>
            {
                if (await system.LastSentAsync(r.UserId, ReminderKinds.Daily, ct) is { } last && McmTime.LocalDate(last) >= today)
                    return false;
                // What their own "My work" shows, read as them.
                var asUser = new DbSessionFactory(dataSource, new FixedUserContext(r.UserId, null));
                var tasks = await new TaskDal(asUser).ListAsync(new TaskListCriteria(TaskListKind.MyOpen), ct);
                var tasksDue = tasks.Any(t => t.DueOn is { } due && due <= today);
                // Renewals at most once a week, counted in days so the week doesn't drift.
                var renewals = false;
                if (!(await system.LastSentAsync(r.UserId, ReminderKinds.Renewals, ct) is { } lastRenewal
                      && McmTime.LocalDate(lastRenewal) > today.AddDays(-RenewalDays)))
                    renewals = (await new TrainingDal(asUser).ListExpiringAsync(ct)).Count > 0
                        || (await new ScreeningDal(asUser).ListExpiringAsync(ct)).Count > 0;
                if (!tasksDue && !renewals)
                    return false;
                return await DeliverAsync(system, r.UserId, r.Email, MailTexts.DailySubject, MailTexts.Daily(tasksDue, renewals, options.AppUrl),
                    renewals ? [ReminderKinds.Daily, ReminderKinds.Renewals] : [ReminderKinds.Daily], [], now, ct);
            });
        }
        return sent;
    }

    private async Task<int> HoursAsync(ReminderDal system, IReadOnlyList<ReminderRecipientData> recipients, DateTimeOffset now, CancellationToken ct)
    {
        var today = McmTime.LocalDate(now);
        var firstOfMonth = new DateOnly(today.Year, today.Month, 1);
        var sent = 0;
        foreach (var r in recipients.Where(r => r.HasPerson))
        {
            // Once a month, from the first; a day the mail server was down is made up later.
            sent += await ForOneAsync(async () =>
            {
                if (await system.LastSentAsync(r.UserId, ReminderKinds.Hours, ct) is { } last && McmTime.LocalDate(last) >= firstOfMonth)
                    return false;
                return await DeliverAsync(system, r.UserId, r.Email, MailTexts.HoursSubject, MailTexts.Hours(options.AppUrl),
                    [ReminderKinds.Hours], [], now, ct);
            });
        }
        return sent;
    }

    /// <summary>One person's reminder: whatever goes wrong is logged and the others go on.</summary>
    private async Task<int> ForOneAsync(Func<Task<bool>> work)
    {
        try
        {
            return await work() ? 1 : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogOneFailed(logger, ex.GetType().Name);
            return 0;
        }
    }

    /// <summary>Sends, then records; an address that just failed waits an hour.</summary>
    private async Task<bool> DeliverAsync(ReminderDal system, Guid userId, string email, string subject, string body,
        string[] kinds, IReadOnlyList<Guid> alertIds, DateTimeOffset now, CancellationToken ct)
    {
        if (retryAt.TryGetValue(email, out var at) && now < at)
            return false;
        if (unrecorded.TryGetValue((userId, kinds[0]), out var sentAt) && now - sentAt < TimeSpan.FromDays(1))
            return false;
        try
        {
            await mail.SendAsync(email, subject, body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            retryAt[email] = now + RetryAfter;
            LogNotSent(logger, ex.GetType().Name);
            return false;
        }
        retryAt.TryRemove(email, out _);
        try
        {
            await system.RecordSentAsync(userId, kinds, alertIds, now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // It went out: don't send it again for a day, though it couldn't be recorded.
            unrecorded[(userId, kinds[0])] = now;
            LogNotRecorded(logger, ex.GetType().Name);
        }
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reminder email was sent but couldn't be recorded ({Error}); it isn't sent again today.")]
    private static partial void LogNotRecorded(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "One person's reminder check failed ({Error}); the others went on.")]
    private static partial void LogOneFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail is not configured (Mail:Host and Mail:From, or Mail:PickupDirectory); reminder emails are off.")]
    private static partial void LogOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reminder email wasn't sent ({Error}); that address is tried again in an hour.")]
    private static partial void LogNotSent(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent {Count} reminder emails.")]
    private static partial void LogSent(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reminder emails failed ({Error}); the next check tries again.")]
    private static partial void LogFailed(ILogger logger, string error);
}

