using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class SettingsDal(DbSessionFactory sessions) : ISettingsDal
{
    public const int MaxUploadLimit = 2048;
    public const int MaxReminderDays = 365;
    public const int MaxExpectedReferences = 10;

    /// <summary>RPT-5: the smallest count a report shows; smaller ones (but not 0) are hidden.</summary>
    public const int MinReportMinCount = 2;
    public const int MaxReportMinCount = 10;

    /// <summary>The stored smallest count, or 3 when it is missing or out of range (the same everywhere).</summary>
    public static int ReportMinCount(string? value)
        => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v)
           && v is >= MinReportMinCount and <= MaxReportMinCount ? v : 3;

    /// <summary>VOL-6: the largest value of an hour of volunteer time, in dollars.</summary>
    public const decimal MaxHourValue = 1000m;

    /// <summary>The stored value of a volunteer hour, or null when it is empty or not a valid amount.</summary>
    public static decimal? HourValue(string? value)
        => decimal.TryParse(value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var v)
           && v is > 0 and <= MaxHourValue && decimal.Round(v, 2) == v ? v : null;

    public async Task<SettingsData> GetAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        var values = (await s.Connection.QueryAsync<(string Name, string Value)>(s.Command(
                "SELECT name, value FROM mcm.setting WHERE name IN ('max_upload_mb', 'training_reminder_days', 'expected_references', 'access_code_days', 'second_factor_skip_mcm_tenant', 'closure_needs_approval', 'report_min_count', 'volunteer_hour_value', 'mail_alerts', 'mail_task_reminders', 'mail_hours_reminder')", null, ct)))
            .ToDictionary(v => v.Name, v => v.Value);
        await s.CommitAsync(ct);
        return new SettingsData(
            Parse(values.GetValueOrDefault("max_upload_mb"), 100),
            Parse(values.GetValueOrDefault("training_reminder_days"), 30),
            Parse(values.GetValueOrDefault("expected_references"), 2),
            Parse(values.GetValueOrDefault("access_code_days"), 7),
            string.Equals(values.GetValueOrDefault("second_factor_skip_mcm_tenant")?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            // On unless set to false: closing without approval is the exception (CASE-7).
            !string.Equals(values.GetValueOrDefault("closure_needs_approval")?.Trim(), "false", StringComparison.OrdinalIgnoreCase),
            ReportMinCount(values.GetValueOrDefault("report_min_count")),
            HourValue(values.GetValueOrDefault("volunteer_hour_value")),
            ReminderDal.On(values, "mail_alerts", true),
            ReminderDal.On(values, "mail_task_reminders", true),
            ReminderDal.On(values, "mail_hours_reminder", false));
    }

    public async Task UpdateAsync(SettingsData settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.MaxUploadMegabytes is < 1 or > MaxUploadLimit)
            throw new ChangeRefusedException($"The upload limit must be 1 to {MaxUploadLimit} MB.");
        if (settings.TrainingReminderDays is < 0 or > MaxReminderDays)
            throw new ChangeRefusedException($"The reminder period must be 0 to {MaxReminderDays} days.");
        if (settings.ExpectedReferences is < 0 or > MaxExpectedReferences)
            throw new ChangeRefusedException($"The expected number of references must be 0 to {MaxExpectedReferences}.");
        if (settings.AccessCodeDays is < 1 or > AccessDal.MaxCodeDays)
            throw new ChangeRefusedException($"Access codes must last 1 to {AccessDal.MaxCodeDays} days.");
        if (settings.ReportMinCount is < MinReportMinCount or > MaxReportMinCount)
            throw new ChangeRefusedException($"The smallest count shown in reports must be {MinReportMinCount} to {MaxReportMinCount}.");
        if (settings.VolunteerHourValue is { } hourValue && (hourValue is <= 0 or > MaxHourValue || decimal.Round(hourValue, 2) != hourValue))
            throw new ChangeRefusedException($"The value of a volunteer hour must be more than $0 and at most ${MaxHourValue:0}, in dollars and cents.");
        await using var s = await sessions.BeginAsync(ct);
        await ListAdmin.EnsureAdministratorAsync(s, ct);
        // Only a changed value is written, so the change log shows what actually changed.
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.setting (name, value)
            VALUES ('max_upload_mb', @upload), ('training_reminder_days', @reminder), ('expected_references', @references), ('access_code_days', @codeDays),
                   ('second_factor_skip_mcm_tenant', @skipSecondFactor), ('closure_needs_approval', @closureApproval),
                   ('report_min_count', @reportMin), ('volunteer_hour_value', @hourValue),
                   ('mail_alerts', @mailAlerts), ('mail_task_reminders', @mailTasks), ('mail_hours_reminder', @mailHours)
            ON CONFLICT (name) DO UPDATE SET value = excluded.value
             WHERE mcm.setting.value IS DISTINCT FROM excluded.value
            """, new
        {
            upload = settings.MaxUploadMegabytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            reminder = settings.TrainingReminderDays.ToString(System.Globalization.CultureInfo.InvariantCulture),
            references = settings.ExpectedReferences.ToString(System.Globalization.CultureInfo.InvariantCulture),
            codeDays = settings.AccessCodeDays.ToString(System.Globalization.CultureInfo.InvariantCulture),
            skipSecondFactor = settings.SkipSecondFactorForMcmTenant ? "true" : "false",
            closureApproval = settings.ClosureNeedsApproval ? "true" : "false",
            reportMin = settings.ReportMinCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            hourValue = settings.VolunteerHourValue?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            mailAlerts = settings.MailAlerts ? "true" : "false",
            mailTasks = settings.MailTaskReminders ? "true" : "false",
            mailHours = settings.MailHoursReminder ? "true" : "false",
        }, ct));
        await s.CommitAsync(ct);
    }

    private static int Parse(string? value, int fallback)
        => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
}
