namespace Mcm.CaseManager.Dal;

/// <summary>
/// Reading the audit logs (AUD-4, AUD-6, AUD-9, AUD-10). Every method checks in SQL that the
/// current user may see what it returns: a record's history needs the record to be visible;
/// the searches and reports need a Director (or, for the audit search, the Administrator).
/// </summary>
public interface IAuditReportDal
{
    /// <summary>
    /// Every change to a record and the rows that belong to it (AUD-6), oldest first. Kinds:
    /// person, inquiry, activity, task, document. Null when the record isn't visible.
    /// </summary>
    Task<IReadOnlyList<ChangeEntryData>?> GetHistoryAsync(string kind, Guid id, CancellationToken ct = default);

    /// <summary>Who opened, viewed or downloaded the record, newest first (AUD-6; Directors).</summary>
    Task<IReadOnlyList<AccessEntryData>> GetViewersAsync(string kind, Guid id, CancellationToken ct = default);

    /// <summary>
    /// Both logs, searched by user, record, action and date (AUD-4; Directors and the
    /// Administrator). Change entries carry the names of the changed fields, never their values.
    /// </summary>
    Task<IReadOnlyList<AuditSearchRowData>> SearchAsync(AuditSearchCriteria criteria, CancellationToken ct = default);

    /// <summary>
    /// Everyone who viewed or did anything with a person or an inquiry, and what, in date
    /// order (AUD-9; Directors). For an inquiry this includes its activities, tasks and files;
    /// for a person, their tasks and files.
    /// </summary>
    Task<IReadOnlyList<AuditSearchRowData>> GetRecordAccessReportAsync(string kind, Guid id, DateTimeOffset? from,
        DateTimeOffset? to, Guid? userId, CancellationToken ct = default);

    /// <summary>Sign-in sessions: start, end and how it ended (AUD-10; Directors), newest first.</summary>
    Task<IReadOnlyList<SignInSessionData>> GetSignInsAsync(Guid? userId, DateTimeOffset? from, DateTimeOffset? to,
        CancellationToken ct = default);

    /// <summary>Every user, active or not, for the report filters (Directors and the Administrator).</summary>
    Task<IReadOnlyList<LookupData>> ListUsersAsync(CancellationToken ct = default);

    /// <summary>Labels for ids found in change values: users, list entries, and records the user can see.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetLabelsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}

/// <summary>Record kinds with a History view.</summary>
public static class HistoryKinds
{
    public const string Person = "person";
    public const string Inquiry = "inquiry";
    public const string Activity = "activity";
    public const string Task = "task";
    public const string Document = "document";
    public const string Case = "case";
    public const string Referral = "referral";

    public static readonly IReadOnlyList<string> All = [Person, Inquiry, Activity, Task, Document, Case, Referral];

    public static string Check(string kind)
        => All.Contains(kind) ? kind : throw new ArgumentException("That kind of record has no history.", nameof(kind));
}

/// <summary>One change-log entry: the whole row for an insert or delete, the changed columns for an update.</summary>
public sealed record ChangeEntryData(
    long Id, DateTimeOffset At, string Table, Guid? RecordId, string Operation, string? UserName, string DbLogin,
    string? OldValues, string? NewValues, bool FromMerged = false);

public sealed record AccessEntryData(
    long Id, DateTimeOffset At, string? UserName, string Action, string? RecordType, string? Detail);

/// <param name="Log">"change", "access", or null for both.</param>
/// <param name="Action">An access action, or "insert"/"update"/"delete" for the change log.</param>
public sealed record AuditSearchCriteria(
    string? Log, Guid? UserId, Guid? RecordId, string? Action, DateTimeOffset? From, DateTimeOffset? To, int Limit = 300);

/// <summary>A row of an audit search or access report.</summary>
/// <param name="What">The access action, or the change operation.</param>
/// <param name="Subject">The record type (access) or table (change).</param>
/// <param name="Detail">Access detail, or the names of the changed fields (never their values).</param>
public sealed record AuditSearchRowData(
    string Log, long Id, DateTimeOffset At, Guid? UserId, string? UserName, string What, string? Subject,
    IReadOnlyList<Guid> RecordIds, Guid? CaseId, string? Detail);

public sealed record SignInSessionData(
    Guid? UserId, string? UserName, string? SessionId, DateTimeOffset SignedInAt, DateTimeOffset? EndedAt,
    string? EndedBy, string? Device);

public static class AuditLimits
{
    /// <summary>The most entries an access report holds; past this, the oldest are left out.</summary>
    public const int AccessReport = 2000;

    /// <summary>The most entries "who has opened this" lists.</summary>
    public const int Viewers = 500;

    /// <summary>The most sessions the sign-in history lists.</summary>
    public const int SignIns = 1000;
}
