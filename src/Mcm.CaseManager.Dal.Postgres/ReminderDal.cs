using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>Who gets a reminder email and when (TASK-3, HOME-4, TEAM-15, VOL-7). Run as the system.</summary>
public sealed class ReminderDal(DbSessionFactory sessions) : IReminderDal
{
    public async Task<ReminderSettingsData> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var values = (await s.Connection.QueryAsync<(string Name, string Value)>(s.Command(
                "SELECT name, value FROM mcm.setting WHERE name IN ('mail_alerts', 'mail_task_reminders', 'mail_hours_reminder')", null, ct)))
            .ToDictionary(v => v.Name, v => v.Value);
        await s.CommitAsync(ct);
        return new ReminderSettingsData(On(values, "mail_alerts", true), On(values, "mail_task_reminders", true), On(values, "mail_hours_reminder", false));
    }

    internal static bool On(IReadOnlyDictionary<string, string> values, string name, bool fallback)
        => values.TryGetValue(name, out var v) && v.Trim() is { Length: > 0 } t
            ? string.Equals(t, "true", StringComparison.OrdinalIgnoreCase)
            : fallback;

    public async Task<IReadOnlyList<ReminderRecipientData>> ListRecipientsAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<(Guid UserId, string Email, bool HasPerson)>(s.Command("""
            SELECT u.id, btrim(u.notice_email), u.person_id IS NOT NULL
              FROM mcm.app_user u
             WHERE u.status = 'active' AND nullif(btrim(u.notice_email), '') IS NOT NULL
             ORDER BY u.id
            """, null, ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => new ReminderRecipientData(r.UserId, r.Email, r.HasPerson))];
    }

    public async Task<IReadOnlyList<PendingAlertsData>> ListPendingAlertsAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<(Guid UserId, string Email, Guid AlertId)>(s.Command("""
            SELECT u.id, btrim(u.notice_email), a.id
              FROM mcm.alert a
              JOIN mcm.app_user u ON u.id = a.user_id
             WHERE a.read_at IS NULL AND a.emailed_at IS NULL AND a.raised_at >= @since
               AND u.status = 'active' AND nullif(btrim(u.notice_email), '') IS NOT NULL
             ORDER BY u.id, a.raised_at
            """, new { since = since.UtcDateTime }, ct));
        await s.CommitAsync(ct);
        return [.. rows.GroupBy(r => (r.UserId, r.Email)).Select(g => new PendingAlertsData(g.Key.UserId, g.Key.Email, [.. g.Select(r => r.AlertId)]))];
    }

    public async Task<DateTimeOffset?> LastSentAsync(Guid userId, string kind, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var at = await s.Connection.ExecuteScalarAsync<DateTime?>(s.Command(
            "SELECT max(sent_at) FROM mcm.reminder_log WHERE user_id = @userId AND kind = @kind", new { userId, kind }, ct));
        await s.CommitAsync(ct);
        return at is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
    }

    public async Task RecordSentAsync(Guid userId, IReadOnlyList<string> kinds, IReadOnlyList<Guid> alertIds, DateTimeOffset sentAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        ArgumentNullException.ThrowIfNull(alertIds);
        await using var s = await sessions.BeginAsync(ct);
        foreach (var kind in kinds)
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.reminder_log (user_id, kind, sent_at) VALUES (@userId, @kind, @sentAt)", new { userId, kind, sentAt = sentAt.UtcDateTime }, ct));
        if (alertIds.Count > 0)
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.alert SET emailed_at = @sentAt WHERE id = ANY(@ids) AND user_id = @userId AND emailed_at IS NULL",
                new { ids = alertIds.ToArray(), userId, sentAt = sentAt.UtcDateTime }, ct));
        await s.CommitAsync(ct);
    }
}
