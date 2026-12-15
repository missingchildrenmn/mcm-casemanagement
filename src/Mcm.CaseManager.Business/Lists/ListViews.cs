using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>One entry of a lookup list, as the Administrator sees it.</summary>
[CslaImplementProperties]
public partial class LookupAdminInfo : ReadOnlyBase<LookupAdminInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Definition { get; private set; }
    public partial int SortOrder { get; private set; }
    public partial bool Retired { get; private set; }
    public partial bool IsTeam { get; private set; }

    /// <summary>Task templates only: when the task is made and how soon it is due, in words (CASE-10).</summary>
    public partial string? TaskWhen { get; private set; }

    [FetchChild]
    private void FetchChild(LookupItemData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(SortOrderProperty, data.SortOrder);
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(IsTeamProperty, data.IsTeam);
        LoadProperty(TaskWhenProperty, data.TaskEvent is { } e ? ListText.TaskWhen(e, data.DueDays, data.TaskPriority) : null);
    }
}

/// <summary>A whole lookup list, retired entries last (ADM-1).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class LookupAdminList : ReadOnlyListBase<LookupAdminList, LookupAdminInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(LookupAdminList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch(string list, [Inject] ILookupAdminDal dal, [Inject] IChildDataPortal<LookupAdminInfo> childPortal)
    {
        var rows = await dal.ListAsync(LookupLists.Check(list));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Something that looks like the name being entered (ADM-4).</summary>
[CslaImplementProperties]
public partial class NameWarningInfo : ReadOnlyBase<NameWarningInfo>
{
    public partial string Kind { get; private set; }
    public partial Guid Id { get; private set; }
    public partial string Path { get; private set; }
    public partial bool Retired { get; private set; }

    public string Text => ListText.WarningText(Kind);

    [FetchChild]
    private void FetchChild(NameWarningData data)
    {
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PathProperty, data.Path);
        LoadProperty(RetiredProperty, data.Retired);
    }
}

/// <summary>
/// Redundancy warnings for a name being entered (ADM-4). They never block saving; the
/// Administrator decides. <c>list</c> is "tag" or one of <see cref="LookupLists"/>.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class NameWarningList : ReadOnlyListBase<NameWarningList, NameWarningInfo>
{
    public const string Tags = "tag";

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(NameWarningList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    /// <param name="list">"tag" or a lookup list.</param>
    /// <param name="id">The entry being edited; <see cref="Guid.Empty"/> for a new one.</param>
    /// <param name="parentId">For a tag, its parent; <see cref="Guid.Empty"/> for the top level.</param>
    /// <param name="name">The name as entered.</param>
    /// <param name="keywords">For a tag, its keywords, comma-separated.</param>
    [Fetch]
    private async Task Fetch(string list, Guid id, Guid parentId, string name, string keywords,
        [Inject] ILookupAdminDal lookups, [Inject] ITagDal tags, [Inject] IAuditDal audit,
        [Inject] IChildDataPortal<NameWarningInfo> childPortal)
    {
        var rows = list == Tags
            ? await tags.CheckAsync(NullIfEmpty(id), NullIfEmpty(parentId), name, TagText.SplitKeywords(keywords))
            : await lookups.CheckNameAsync(LookupLists.Check(list), NullIfEmpty(id), name);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: list,
            RecordIds: [.. rows.Select(r => r.Id)], Detail: "similar names"));
    }

    internal static Guid? NullIfEmpty(Guid id) => id == Guid.Empty ? null : id;
}

/// <summary>Two entries that look redundant (ADM-4).</summary>
[CslaImplementProperties]
public partial class DuplicateInfo : ReadOnlyBase<DuplicateInfo>
{
    public partial string Kind { get; private set; }
    public partial Guid FirstId { get; private set; }
    public partial string FirstPath { get; private set; }
    public partial Guid SecondId { get; private set; }
    public partial string SecondPath { get; private set; }

    public string Text => ListText.DuplicateText(Kind);

    [FetchChild]
    private void FetchChild(DuplicateData data)
    {
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(FirstIdProperty, data.FirstId);
        LoadProperty(FirstPathProperty, data.FirstPath);
        LoadProperty(SecondIdProperty, data.SecondId);
        LoadProperty(SecondPathProperty, data.SecondPath);
    }
}

/// <summary>The "possible duplicates" list for the tags or a lookup list (ADM-4).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class DuplicateList : ReadOnlyListBase<DuplicateList, DuplicateInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(DuplicateList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch(string list, [Inject] ILookupAdminDal lookups, [Inject] ITagDal tags,
        [Inject] IAuditDal audit, [Inject] IChildDataPortal<DuplicateInfo> childPortal)
    {
        var rows = list == NameWarningList.Tags
            ? await tags.ListDuplicatesAsync()
            : await lookups.ListDuplicatesAsync(LookupLists.Check(list));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: list,
            RecordIds: [.. rows.SelectMany(r => new[] { r.FirstId, r.SecondId }).Distinct()], Detail: "possible duplicates"));
    }
}
