namespace Mcm.CaseManager.Dal;

/// <summary>
/// The Administrator's settings (ADM-1): the largest upload (DOC-9) and the training reminder
/// period (TEAM-15). Changes need the Administrator role, checked in SQL.
/// </summary>
public interface ISettingsDal
{
    Task<SettingsData> GetAsync(CancellationToken ct = default);

    Task UpdateAsync(SettingsData settings, CancellationToken ct = default);
}

public sealed record SettingsData(int MaxUploadMegabytes, int TrainingReminderDays);
