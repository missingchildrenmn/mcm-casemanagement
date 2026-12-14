namespace Mcm.CaseManager.Dal;

/// <summary>
/// Tasks (requirements TASK-1, TASK-2). Visibility comes from <c>mcm.can_see_task</c>: a task
/// linked to a record is visible to whoever may see the record; an unlinked one to its owner,
/// its creator and Directors.
/// </summary>
public interface ITaskDal
{
    Task<TaskData?> GetAsync(Guid taskId, CancellationToken ct = default);

    /// <summary>Throws <see cref="RecordNotFoundException"/> if the user can't see the linked record.</summary>
    Task<(Guid Id, long Version)> InsertAsync(TaskData task, CancellationToken ct = default);

    /// <summary>Throws <see cref="ConcurrencyException"/> if someone else saved it first.</summary>
    Task<long> UpdateAsync(TaskData task, CancellationToken ct = default);

    Task<IReadOnlyList<TaskListItemData>> ListAsync(TaskListCriteria criteria, CancellationToken ct = default);

    /// <summary>TASK-4: the people with open tasks the Director can see; empty for anyone else.</summary>
    Task<IReadOnlyList<TaskOwnerData>> ListOwnersAsync(CancellationToken ct = default);

    /// <summary>
    /// TASK-4: gives a Director's visible open tasks of <paramref name="fromUserId"/> to
    /// <paramref name="toUserId"/>. A task whose record the new owner can't see stays where it
    /// is. Returns how many moved and how many stayed. Refused when the Director's visible open
    /// tasks of that person are no longer the ones they looked at (<paramref name="fingerprint"/>
    /// from <see cref="ListOwnersAsync"/>).
    /// </summary>
    Task<(int Moved, int Kept)> ReassignOpenAsync(Guid fromUserId, Guid toUserId, string fingerprint, CancellationToken ct = default);

    /// <summary>The name or number of a linked record, if the user may see it.</summary>
    Task<string?> GetRecordLabelAsync(RecordRef record, CancellationToken ct = default);
}

/// <summary>
/// A record a task or document is linked to. Tasks hang only on a person, inquiry or case; a
/// file can also hang on a team member's training, screening or reference (certificate copies,
/// results and letters), which is then its only link.
/// </summary>
public sealed record RecordRef(string Kind, Guid Id)
{
    public const string Person = "person";
    public const string Inquiry = "inquiry";
    public const string Case = "case";
    public const string Training = "training";
    public const string Screening = "screening";
    public const string Reference = "reference";
    public const string Incident = "incident";

    /// <summary>A signed consent form on a case (PER-9): its files are the form and the signer's legal documents.</summary>
    public const string Consent = "consent";

    /// <summary>Publicity about a case (CASE-19): its files are the copies.</summary>
    public const string Publicity = "publicity";

    /// <summary>A background finding on a case participant (BGC-4): its files are copies of the records found.</summary>
    public const string Finding = "finding";

    /// <summary>A referral (REF-2): only to list its follow-up tasks; a task itself is linked to the referral's case or inquiry.</summary>
    public const string Referral = "referral";

    public static RecordRef? From(Guid? personId, Guid? inquiryId, Guid? caseId)
        => personId is { } p ? new(Person, p)
         : inquiryId is { } i ? new(Inquiry, i)
         : caseId is { } c ? new(Case, c)
         : null;

    public static RecordRef? From(Guid? personId, Guid? inquiryId, Guid? caseId, string? teamKind, Guid? teamRecordId)
        => teamKind is not null && teamRecordId is { } t ? new(teamKind, t) : From(personId, inquiryId, caseId);

    /// <summary>An outside record on a PEP's file (PEP-3): its files are seen with it.</summary>
    public const string PepRecord = "pep_record";

    /// <summary>A note on a PEP's file (PEP-12): documents not tied to a case are attached to one.</summary>
    public const string PepNote = "pep_note";

    public static bool IsTeamKind(string? kind) => kind is Training or Screening or Reference or Incident or Consent or Publicity or Finding or PepRecord or PepNote;

    /// <summary>A record kept on a case whose files are seen with the case.</summary>
    public static bool IsCaseRecordKind(string? kind) => kind is Consent or Publicity or Finding;

    /// <summary>
    /// A record whose files stay only on it, kept in the link's record-file columns: a team
    /// member's training, screening, reference or incident, or a case's consent form or publicity.
    /// </summary>
    public bool IsTeam => IsTeamKind(Kind);

    public Guid? PersonId => Kind == Person ? Id : null;
    public Guid? InquiryId => Kind == Inquiry ? Id : null;
    public Guid? CaseId => Kind == Case ? Id : null;
    public string? TeamKind => IsTeam ? Kind : null;
    public Guid? TeamRecordId => IsTeam ? Id : null;
}

public sealed record TaskData(
    Guid Id,
    string Title,
    string? Notes,
    Guid OwnerUserId,
    string? OwnerName,
    DateOnly? DueOn,
    string Priority,
    string Status,
    RecordRef? Record,
    string? RecordLabel,
    DateTimeOffset? CompletedAt,
    string? CompletedByName,
    string? CompletionNote,
    string? CreatedByName,
    long Version,
    Guid? PublicityId = null,
    string? PublicityLabel = null,
    Guid? ReferralId = null,
    string? ReferralLabel = null);

public enum TaskListKind
{
    /// <summary>The user's open tasks, overdue first (HOME-2, TASK-2).</summary>
    MyOpen,

    /// <summary>All tasks on one record, open first.</summary>
    ForRecord,

    /// <summary>
    /// TASK-4: everyone's open tasks (or one owner's), for Directors; only tasks on records the
    /// Director may see, as everywhere else.
    /// </summary>
    AllOpen,
}

/// <param name="OwnerId">For <see cref="TaskListKind.AllOpen"/>: only this owner's tasks, or null for everyone's.</param>
public sealed record TaskListCriteria(TaskListKind Kind, RecordRef? Record = null, int Limit = 200, Guid? OwnerId = null);

/// <summary>TASK-4: someone with open tasks the Director can see, and how many are overdue.</summary>
/// <param name="Fingerprint">Identifies exactly these open tasks, so a reassign moves only what was shown.</param>
public sealed record TaskOwnerData(Guid UserId, string Name, int Open, int Overdue, string Fingerprint);

public sealed record TaskListItemData(
    Guid Id,
    string Title,
    Guid OwnerUserId,
    string? OwnerName,
    DateOnly? DueOn,
    string Priority,
    string Status,
    RecordRef? Record,
    string? RecordLabel);
