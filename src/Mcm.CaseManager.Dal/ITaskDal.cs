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

    /// <summary>The name or number of a linked record, if the user may see it.</summary>
    Task<string?> GetRecordLabelAsync(RecordRef record, CancellationToken ct = default);
}

/// <summary>A record a task or document is linked to.</summary>
public sealed record RecordRef(string Kind, Guid Id)
{
    public const string Person = "person";
    public const string Inquiry = "inquiry";
    public const string Case = "case";

    public static RecordRef? From(Guid? personId, Guid? inquiryId, Guid? caseId)
        => personId is { } p ? new(Person, p)
         : inquiryId is { } i ? new(Inquiry, i)
         : caseId is { } c ? new(Case, c)
         : null;

    public Guid? PersonId => Kind == Person ? Id : null;
    public Guid? InquiryId => Kind == Inquiry ? Id : null;
    public Guid? CaseId => Kind == Case ? Id : null;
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
    long Version);

public enum TaskListKind
{
    /// <summary>The user's open tasks, overdue first (HOME-2, TASK-2).</summary>
    MyOpen,

    /// <summary>All tasks on one record, open first.</summary>
    ForRecord,
}

public sealed record TaskListCriteria(TaskListKind Kind, RecordRef? Record = null, int Limit = 200);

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
