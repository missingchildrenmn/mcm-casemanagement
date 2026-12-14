namespace Mcm.CaseManager.Dal;

/// <summary>
/// Content-free reminder emails (TASK-3, HOME-4, TEAM-15, VOL-7), run as the system. Only who
/// gets a reminder and when; what each user has due is read under that user's own identity,
/// through the same data-layer checks as their "My work" page.
/// </summary>
public interface IReminderDal
{
    /// <summary>Which kinds of email the Administrator has turned on.</summary>
    Task<ReminderSettingsData> GetSettingsAsync(CancellationToken ct = default);

    /// <summary>Active users with a notice email address.</summary>
    Task<IReadOnlyList<ReminderRecipientData>> ListRecipientsAsync(CancellationToken ct = default);

    /// <summary>Unread alerts not yet emailed, raised since <paramref name="since"/>, by active users with an address.</summary>
    Task<IReadOnlyList<PendingAlertsData>> ListPendingAlertsAsync(DateTimeOffset since, CancellationToken ct = default);

    /// <summary>When a reminder of <paramref name="kind"/> was last sent to the user, if ever.</summary>
    Task<DateTimeOffset?> LastSentAsync(Guid userId, string kind, CancellationToken ct = default);

    /// <summary>Records that a reminder was sent at <paramref name="sentAt"/> (the check's clock), and marks the alerts it covered as emailed.</summary>
    Task RecordSentAsync(Guid userId, IReadOnlyList<string> kinds, IReadOnlyList<Guid> alertIds, DateTimeOffset sentAt, CancellationToken ct = default);
}

public static class ReminderKinds
{
    public const string Alerts = "alerts";
    public const string Daily = "daily";
    public const string Renewals = "renewals";
    public const string Hours = "hours";
}

public sealed record ReminderSettingsData(bool Alerts, bool TaskReminders, bool HoursReminder);

/// <param name="HasPerson">The account is linked to a person record (VOL-7 goes only to them).</param>
public sealed record ReminderRecipientData(Guid UserId, string Email, bool HasPerson);

public sealed record PendingAlertsData(Guid UserId, string Email, IReadOnlyList<Guid> AlertIds);
