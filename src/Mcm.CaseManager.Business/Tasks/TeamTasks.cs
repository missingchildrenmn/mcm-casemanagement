using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Tasks;

// TASK-4: Directors see and reassign anyone's tasks. As everywhere, only tasks on records the
// Director may see (TEAM-11 keeps a Director out of a case they take part in).

/// <summary>Someone with open tasks, and how many are overdue.</summary>
[CslaImplementProperties]
public partial class TaskOwnerInfo : ReadOnlyBase<TaskOwnerInfo>
{
    public partial Guid UserId { get; private set; }
    public partial string Name { get; private set; }
    public partial int Open { get; private set; }
    public partial int Overdue { get; private set; }

    /// <summary>Identifies exactly these open tasks, for <see cref="ReassignTasksCommand"/>.</summary>
    public partial string Fingerprint { get; private set; }

    [FetchChild]
    private void FetchChild(TaskOwnerData data)
    {
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(OpenProperty, data.Open);
        LoadProperty(OverdueProperty, data.Overdue);
        LoadProperty(FingerprintProperty, data.Fingerprint);
    }
}

/// <summary>TASK-4: the people with open tasks, for Directors. Names and counts only.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TaskOwnerList : ReadOnlyListBase<TaskOwnerList, TaskOwnerInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TaskOwnerList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch([Inject] ITaskDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<TaskOwnerInfo> childPortal)
    {
        var rows = await dal.ListOwnersAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // Counts of task records, by person: logged like a search over them.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "task", Detail: "task owners"));
    }
}

/// <summary>
/// TASK-4: a Director gives someone's open tasks to someone else, for example when a volunteer
/// steps back. A task whose record the new owner can't see stays, and is counted in <see cref="Kept"/>.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ReassignTasksCommand : CommandBase<ReassignTasksCommand>
{
    public partial int Moved { get; private set; }
    public partial int Kept { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ReassignTasksCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <param name="fingerprint">The <see cref="TaskOwnerInfo.Fingerprint"/> of the list the Director was shown; refused if it changed.</param>
    [Execute]
    private async Task Execute(Guid fromUserId, Guid toUserId, string fingerprint, [Inject] ITaskDal dal)
    {
        var (moved, kept) = await dal.ReassignOpenAsync(fromUserId, toUserId, fingerprint);
        LoadProperty(MovedProperty, moved);
        LoadProperty(KeptProperty, kept);
    }
}
