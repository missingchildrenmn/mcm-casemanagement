namespace Mcm.CaseManager.Dal;

/// <summary>
/// The Administrator's settings (ADM-1): the largest upload (DOC-9) and the training reminder
/// period (TEAM-15), which applies to screenings too (TEAM-20), and the expected number of
/// references (TEAM-23), how long access codes last (ADM-6), whether accounts in MCM's Microsoft 365 organization skip the app's second factor (SEC-1), the value of an hour of volunteer time (VOL-6), and which reminder emails are sent (TASK-3, HOME-4, VOL-7). Changes need the Administrator role, checked in SQL.
/// </summary>
public interface ISettingsDal
{
    Task<SettingsData> GetAsync(CancellationToken ct = default);

    Task UpdateAsync(SettingsData settings, CancellationToken ct = default);
}

public sealed record SettingsData(int MaxUploadMegabytes, int TrainingReminderDays, int ExpectedReferences, int AccessCodeDays, bool SkipSecondFactorForMcmTenant,
    bool ClosureNeedsApproval, int ReportMinCount, decimal? VolunteerHourValue,
    bool MailAlerts = true, bool MailTaskReminders = true, bool MailHoursReminder = false);
