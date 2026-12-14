namespace Mcm.CaseManager.Dal;

/// <summary>
/// Volunteer hours (VOL-1 to VOL-5). People see and change their own entries; Directors see and
/// correct everyone's and enter hours for team members who don't use the system. Checked in SQL
/// (mcm.can_see_time).
/// </summary>
public interface ITimeDal
{
    /// <summary>What "Log time" needs for the current user; null when their account has no person record.</summary>
    Task<TimeLogContextData?> GetLogContextAsync(CancellationToken ct = default);

    /// <summary>A person's entries in a period (MCM's dates, both included); null when the user may not see them.</summary>
    Task<TimeEntryListData?> ListAsync(Guid personId, DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>An entry, or null when the user may not see it.</summary>
    Task<TimeEntryData?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Whether the user may enter hours for the person (themselves, or anyone for a Director).</summary>
    Task<bool> CanEnterAsync(Guid personId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(TimeEntryUpdate entry, CancellationToken ct = default);

    Task<long> UpdateAsync(TimeEntryUpdate entry, CancellationToken ct = default);

    /// <summary>Removes the entry if it is still at <paramref name="version"/>.</summary>
    Task DeleteAsync(Guid id, long version, CancellationToken ct = default);

    /// <summary>
    /// VOL-4: what to offer after an activity is saved: its duration in hours when the user recorded
    /// it, has a person record and hasn't logged it yet; otherwise null.
    /// </summary>
    Task<ActivityTimeOfferData?> GetActivityOfferAsync(Guid activityId, CancellationToken ct = default);

    /// <summary>The people a Director may enter hours for: everyone who is or was on the team.</summary>
    Task<IReadOnlyList<LookupData>> ListTeamAsync(CancellationToken ct = default);

    /// <summary>The time types to choose from (current, plus <paramref name="keep"/> if retired).</summary>
    Task<IReadOnlyList<LookupData>> ListTypesAsync(Guid? keep, CancellationToken ct = default);

    /// <summary>The person's own cases (assigned, now or before), for linking an entry (VOL-1).</summary>
    Task<IReadOnlyList<LookupData>> ListCasesAsync(Guid personId, CancellationToken ct = default);

    /// <summary>
    /// VOL-6: hours by person and kind of time for entries that start in the period (MCM's dates,
    /// both included), with the value of an hour; null unless the user is a Director.
    /// </summary>
    Task<HoursReportData?> GetReportAsync(DateOnly from, DateOnly to, CancellationToken ct = default);
}

/// <param name="HourValue">VOL-6: dollars an hour, or null when MCM doesn't value volunteer time.</param>
public sealed record HoursReportData(decimal? HourValue, IReadOnlyList<HoursReportRow> Rows);

public sealed record HoursReportRow(Guid PersonId, string PersonName, string TypeName, decimal Hours, int Entries);

/// <param name="CaseId">The activity's case, when it is one of the user's own.</param>
public sealed record ActivityTimeOfferData(decimal Hours, DateOnly On, Guid? CaseId);

public static class TimeLimits
{
    public const decimal MaxHours = 1000m;
    public const int Note = 1000;
}

/// <param name="LastTypeId">VOL-2: the type the user last logged, to start from.</param>
/// <param name="YearHours">The user's hours this calendar year.</param>
public sealed record TimeLogContextData(Guid PersonId, Guid? LastTypeId, decimal YearHours);

public sealed record TimeEntryListData(Guid PersonId, string PersonName, bool CanEnter, IReadOnlyList<TimeEntryData> Entries);

public sealed record TimeEntryData(
    Guid Id,
    Guid PersonId,
    string PersonName,
    DateOnly WorkedOn,
    DateOnly? PeriodEnd,
    decimal Hours,
    Guid TimeTypeId,
    string TimeTypeName,
    Guid? CaseId,
    string? CaseNumber,
    Guid? ActivityId,
    string? Note,
    string? EnteredByName,
    bool CanEdit,
    long Version);

public sealed record TimeEntryUpdate(
    Guid Id,
    Guid PersonId,
    DateOnly WorkedOn,
    DateOnly? PeriodEnd,
    decimal Hours,
    Guid TimeTypeId,
    Guid? CaseId,
    Guid? ActivityId,
    string? Note,
    long Version);
