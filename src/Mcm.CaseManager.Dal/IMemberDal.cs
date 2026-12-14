namespace Mcm.CaseManager.Dal;

/// <summary>
/// A team member's incidents and reprimands (TEAM-26, TEAM-27), other milestones (TEAM-29) and
/// timeline (TEAM-28, TEAM-30). Incidents are for Directors only, never their own, and only for
/// team members; milestones are seen by Directors and the person and changed by Directors, never
/// their own. All checked in SQL.
/// </summary>
public interface IMemberDal
{
    /// <summary>A person's incidents and reprimands, or null if the user may not see them.</summary>
    Task<IReadOnlyList<PersonIncidentData>?> GetIncidentsAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Directors only, not on their own record, and only for a team member.</summary>
    Task EnsureCanEditAsync(Guid personId, CancellationToken ct = default);

    Task<Guid> InsertIncidentAsync(Guid personId, PersonIncidentData incident, CancellationToken ct = default);

    Task UpdateIncidentAsync(Guid personId, PersonIncidentData incident, CancellationToken ct = default);

    /// <summary>A person's milestones, or null if the user may not see them.</summary>
    Task<IReadOnlyList<PersonMilestoneData>?> GetMilestonesAsync(Guid personId, CancellationToken ct = default);

    Task<Guid> InsertMilestoneAsync(Guid personId, PersonMilestoneData milestone, CancellationToken ct = default);

    Task UpdateMilestoneAsync(Guid personId, PersonMilestoneData milestone, CancellationToken ct = default);

    Task DeleteMilestoneAsync(Guid personId, Guid id, long version, CancellationToken ct = default);

    /// <summary>Active incident types (a reference list).</summary>
    Task<IReadOnlyList<LookupData>> ListIncidentTypesAsync(CancellationToken ct = default);

    /// <summary>Active milestone types (a reference list).</summary>
    Task<IReadOnlyList<LookupData>> ListMilestoneTypesAsync(CancellationToken ct = default);

    /// <summary>
    /// A member's timeline, oldest first: in full for a Director (not their own), limited to
    /// positions, trainings, certifications and milestones for the person themselves (TEAM-30);
    /// null for anyone else.
    /// </summary>
    Task<TimelineData?> GetTimelineAsync(Guid personId, CancellationToken ct = default);
}

public static class IncidentStatus
{
    public const string Open = "open";
    public const string Resolved = "resolved";

    public static readonly IReadOnlyList<string> All = [Open, Resolved];
}

public sealed record PersonIncidentData(
    Guid Id, Guid IncidentTypeId, string TypeName, DateOnly OccurredOn, string Description, string? ReportedBy,
    string? ActionTaken, string? FollowUp, string Status, DateOnly? ResolvedOn, DateOnly? InformedOn, DateOnly? AcknowledgedOn,
    string? CaseNumber, int FileCount = 0, long Version = 0);

public sealed record PersonMilestoneData(
    Guid Id, Guid MilestoneTypeId, string TypeName, DateOnly OccurredOn, string? Note, string? RecordedByName = null, long Version = 0);

/// <param name="Full">The Director's view; otherwise the person's own, limited one.</param>
public sealed record TimelineData(bool Full, IReadOnlyList<TimelineEntryData> Entries);

/// <param name="Kind">position, training, screening, reference, case, incident, milestone or hours.</param>
/// <param name="What">What happened, such as "Started as Volunteer".</param>
/// <param name="Detail">A short addition (a note, a status), if any.</param>
public sealed record TimelineEntryData(DateOnly On, string Kind, string What, string? Detail);

public static class TimelineKinds
{
    public const string Position = "position";
    public const string Training = "training";
    public const string Screening = "screening";
    public const string Reference = "reference";
    public const string Case = "case";
    public const string Incident = "incident";
    public const string Milestone = "milestone";

    /// <summary>VOL-6: a calendar year's volunteer hours, dated the year's last day (today for this year).</summary>
    public const string Hours = "hours";

    public static readonly IReadOnlyList<string> All = [Position, Training, Screening, Reference, Case, Incident, Milestone, Hours];

    /// <summary>The kinds a member sees on their own timeline (TEAM-30).</summary>
    public static readonly IReadOnlyList<string> Own = [Position, Training, Milestone, Hours];
}
