using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Tasks;

/// <summary>One task in a list.</summary>
[CslaImplementProperties]
public partial class TaskInfo : ReadOnlyBase<TaskInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Title { get; private set; }
    public partial Guid OwnerUserId { get; private set; }
    public partial string? OwnerName { get; private set; }
    public partial DateTime? DueOn { get; private set; }
    public partial string Priority { get; private set; }
    public partial string Status { get; private set; }
    public partial string? RecordKind { get; private set; }
    public partial Guid? RecordId { get; private set; }
    public partial string? RecordLabel { get; private set; }

    public bool IsOpen => Status == TaskValues.StatusOpen;

    /// <summary>Open and due before today in Minnesota (TASK-2).</summary>
    public bool IsOverdue(DateOnly today) => IsOpen && DueOn is { } due && DateOnly.FromDateTime(due) < today;

    /// <summary>Open and due today or within the next <paramref name="days"/> days (TASK-2).</summary>
    public bool IsDueSoon(DateOnly today, int days = 3)
        => IsOpen && DueOn is { } due && DateOnly.FromDateTime(due) >= today && DateOnly.FromDateTime(due) <= today.AddDays(days);

    [FetchChild]
    private void FetchChild(TaskListItemData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(OwnerUserIdProperty, data.OwnerUserId);
        LoadProperty(OwnerNameProperty, data.OwnerName);
        LoadProperty(DueOnProperty, data.DueOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(PriorityProperty, data.Priority);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(RecordKindProperty, data.Record?.Kind);
        LoadProperty(RecordIdProperty, data.Record?.Id);
        LoadProperty(RecordLabelProperty, data.RecordLabel);
    }
}

/// <summary>
/// The user's open tasks, overdue first (HOME-2, TASK-2), or the tasks on one record. Filtered
/// in SQL by who may see each task, and access-logged.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TaskList : ReadOnlyListBase<TaskList, TaskInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TaskList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <param name="kind">Which list.</param>
    /// <param name="recordKind">For <see cref="TaskListKind.ForRecord"/>: person, inquiry or case; otherwise empty.</param>
    /// <param name="recordId">For <see cref="TaskListKind.ForRecord"/>; otherwise <see cref="Guid.Empty"/>.</param>
    [Fetch]
    private async Task Fetch(
        TaskListKind kind,
        string recordKind,
        Guid recordId,
        [Inject] ITaskDal dal,
        [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<TaskInfo> childPortal)
    {
        if (kind is not (TaskListKind.MyOpen or TaskListKind.ForRecord))
            throw new ArgumentOutOfRangeException(nameof(kind), "Everyone's tasks are fetched by owner.");
        var record = kind == TaskListKind.ForRecord ? new RecordRef(TaskValues.CheckKind(recordKind), recordId) : null;
        var rows = await dal.ListAsync(new TaskListCriteria(kind, record));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await LogAsync(audit, kind, record, rows, null);
    }

    /// <summary>TASK-4: everyone's open tasks, or one owner's (<paramref name="ownerId"/>), for Directors.</summary>
    [Fetch]
    private async Task Fetch(
        Guid ownerId,
        [Inject] ITaskDal dal,
        [Inject] IAuditDal audit,
        [Inject] ApplicationContext applicationContext,
        [Inject] IChildDataPortal<TaskInfo> childPortal)
    {
        if (!applicationContext.Principal.IsInRole(McmRoles.Director))
            throw new Csla.Security.SecurityException("Everyone's tasks are for Directors.");
        var rows = await dal.ListAsync(new TaskListCriteria(TaskListKind.AllOpen, Limit: 500, OwnerId: ownerId == Guid.Empty ? null : ownerId));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await LogAsync(audit, TaskListKind.AllOpen, null, rows, ownerId == Guid.Empty ? "everyone" : $"owner {ownerId}");
    }

    private static async Task LogAsync(IAuditDal audit, TaskListKind kind, RecordRef? record, IReadOnlyList<TaskListItemData> rows, string? whose)
    {
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.Search, RecordType: "task", RecordIds: [.. rows.Select(r => r.Id)],
                CaseId: record?.CaseId ?? (record?.Kind == RecordRef.Referral ? rows.Select(r => r.Record?.CaseId).FirstOrDefault(c => c is not null) : null),
                Detail: record is not null ? $"task list: {kind} {record.Kind} {record.Id}" : whose is not null ? $"task list: {kind} {whose}" : $"task list: {kind}"));
    }
}
