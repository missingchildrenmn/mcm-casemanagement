using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Category changes (CASE-14), tags with history (CASE-15, CASE-16), closure requests and their
// approval (CASE-7, CASE-13, CASE-23) and reopening. Checked again in SQL.

/// <summary>A tag on the case, now or before (CASE-16).</summary>
[CslaImplementProperties]
public partial class CaseTagInfo : ReadOnlyBase<CaseTagInfo>
{
    public partial Guid TagId { get; private set; }
    public partial string Path { get; private set; }
    public partial string? Definition { get; private set; }
    public partial DateTime AddedAt { get; private set; }
    public partial string? AddedBy { get; private set; }
    public partial DateTime? RemovedAt { get; private set; }
    public partial string? RemovedBy { get; private set; }

    public bool IsCurrent => RemovedAt is null;

    [FetchChild]
    private void FetchChild(CaseTagData data)
    {
        LoadProperty(TagIdProperty, data.TagId);
        LoadProperty(PathProperty, data.Path);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(AddedAtProperty, data.AddedAt);
        LoadProperty(AddedByProperty, data.AddedBy);
        LoadProperty(RemovedAtProperty, data.RemovedAt);
        LoadProperty(RemovedByProperty, data.RemovedBy);
    }
}

public partial class CaseTagList : ReadOnlyListBase<CaseTagList, CaseTagInfo>
{
    public IEnumerable<CaseTagInfo> Current => this.Where(t => t.IsCurrent);

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CaseTagData> rows, [Inject] IChildDataPortal<CaseTagInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A change of the case's current category (CASE-14).</summary>
[CslaImplementProperties]
public partial class CategoryChangeInfo : ReadOnlyBase<CategoryChangeInfo>
{
    public partial string FromCategory { get; private set; }
    public partial string ToCategory { get; private set; }
    public partial string Reason { get; private set; }
    public partial DateTime ChangedAt { get; private set; }
    public partial string? ChangedBy { get; private set; }

    [FetchChild]
    private void FetchChild(CategoryChangeData data)
    {
        LoadProperty(FromCategoryProperty, data.FromCategory);
        LoadProperty(ToCategoryProperty, data.ToCategory);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(ChangedAtProperty, data.ChangedAt);
        LoadProperty(ChangedByProperty, data.ChangedBy);
    }
}

public partial class CategoryChangeList : ReadOnlyListBase<CategoryChangeList, CategoryChangeInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CategoryChangeData> rows, [Inject] IChildDataPortal<CategoryChangeInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A request to close the case and its decision (CASE-7).</summary>
[CslaImplementProperties]
public partial class ClosureRequestInfo : ReadOnlyBase<ClosureRequestInfo>
{
    public partial Guid Id { get; private set; }
    public partial DateTime RequestedAt { get; private set; }
    public partial string? RequestedBy { get; private set; }
    public partial string Reason { get; private set; }
    public partial string ClosingCategory { get; private set; }
    public partial string? Decision { get; private set; }
    public partial DateTime? DecidedAt { get; private set; }
    public partial string? DecidedBy { get; private set; }
    public partial string? DecisionNote { get; private set; }

    public bool IsPending => Decision is null;

    [FetchChild]
    private void FetchChild(ClosureRequestSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(RequestedAtProperty, data.RequestedAt);
        LoadProperty(RequestedByProperty, data.RequestedBy);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(ClosingCategoryProperty, data.ClosingCategory);
        LoadProperty(DecisionProperty, data.Decision);
        LoadProperty(DecidedAtProperty, data.DecidedAt);
        LoadProperty(DecidedByProperty, data.DecidedBy);
        LoadProperty(DecisionNoteProperty, data.DecisionNote);
    }
}

public partial class ClosureRequestList : ReadOnlyListBase<ClosureRequestList, ClosureRequestInfo>
{
    public ClosureRequestInfo? Pending => this.FirstOrDefault(r => r.IsPending);

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ClosureRequestSummaryData> rows, [Inject] IChildDataPortal<ClosureRequestInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Changes the current category of an open case, with a reason (CASE-14).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ChangeCategoryCommand : CommandBase<ChangeCategoryCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ChangeCategoryCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid categoryId, string reason, [Inject] ICaseStatusDal dal)
    {
        await dal.ChangeCategoryAsync(caseId, categoryId, reason);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Adds a tag to a case (CASE-15).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class AddCaseTagCommand : CommandBase<AddCaseTagCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AddCaseTagCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid tagId, [Inject] ICaseStatusDal dal)
    {
        await dal.AddTagAsync(caseId, tagId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Removes a tag from a case; the history keeps it (CASE-16).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RemoveCaseTagCommand : CommandBase<RemoveCaseTagCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RemoveCaseTagCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid tagId, [Inject] ICaseStatusDal dal)
    {
        await dal.RemoveTagAsync(caseId, tagId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>A Director approves or declines a waiting closure request (CASE-7).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class DecideClosureCommand : CommandBase<DecideClosureCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(DecideClosureCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid caseId, Guid requestId, bool approve, string note, [Inject] ICaseStatusDal dal)
    {
        await dal.DecideClosureAsync(caseId, requestId, approve, string.IsNullOrWhiteSpace(note) ? null : note);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Reopens a closed case, with a reason (CASE-7).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ReopenCaseCommand : CommandBase<ReopenCaseCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ReopenCaseCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.Intake));

    [Execute]
    private async Task Execute(Guid caseId, string reason, [Inject] ICaseStatusDal dal)
    {
        await dal.ReopenAsync(caseId, reason);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>
/// A request to close a case (CASE-7) with its closing category (CASE-13, defaulting to the
/// current one) and the review of its tags: each current tag kept or removed (CASE-23). It closes
/// the case at once when no approval is needed or a Director makes it.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseClosureEdit : BusinessBase<CaseClosureEdit>
{
    public partial Guid CaseId { get; private set; }
    public partial string CaseNumber { get; private set; }

    [Display(Name = "Why the case is closing")]
    public partial string Reason { get; set; }

    [Display(Name = "Closing category")]
    public partial Guid? ClosingCategoryId { get; set; }

    /// <summary>Tags unticked on the checklist, as comma-separated ids.</summary>
    public partial string RemoveTagIds { get; set; }

    public partial CaseTagList Tags { get; private set; }

    /// <summary>The current category, the closing category's starting value; it may be retired since.</summary>
    public partial Guid CurrentCategoryId { get; private set; }
    public partial string CurrentCategory { get; private set; }

    /// <summary>Whether saving closes the case at once (no approval needed, or a Director).</summary>
    public partial bool ClosesNow { get; private set; }

    /// <summary>After saving: whether the case is closed (or waiting for a Director).</summary>
    public partial bool Closed { get; private set; }

    /// <summary>
    /// HIST-1: a case entered from the paper files, closing for the first time, closes at once on
    /// the day its file gives. Reopened in the app, it closes like any other case.
    /// </summary>
    public partial bool BackEntered { get; private set; }

    [Display(Name = "Closed on (from the paper file)")]
    public partial DateTime? ClosedOn { get; set; }

    public IReadOnlyList<Guid> RemovedTags => [.. RemoveTagIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)];

    public bool Keeps(Guid tagId) => !RemovedTags.Contains(tagId);

    public void SetKeep(Guid tagId, bool keep)
    {
        var removed = RemovedTags.Where(t => t != tagId).ToList();
        if (!keep)
            removed.Add(tagId);
        RemoveTagIds = string.Join(',', removed);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(ReasonProperty) { MessageText = "Give the reason for closing the case." });
        BusinessRules.AddRule(new Required(ClosingCategoryIdProperty) { MessageText = "Choose the closing category (CASE-13)." });
        BusinessRules.AddRule(new ClosedOnRule(ClosedOnProperty, BackEnteredProperty));
        BusinessRules.AddRule(new NotInFutureRule(ClosedOnProperty, "The day the case closed can't be in the future."));
    }

    /// <summary>A back-entered case needs the day it closed; any other case closes today.</summary>
    private sealed class ClosedOnRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _backEntered;

        public ClosedOnRule(Csla.Core.IPropertyInfo closedOn, Csla.Core.IPropertyInfo backEntered)
            : base(closedOn)
        {
            _backEntered = backEntered;
            InputProperties.Add(closedOn);
            InputProperties.Add(backEntered);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_backEntered] is true && context.InputPropertyValues[PrimaryProperty!] is null)
                context.AddErrorResult("Give the day the paper file says the case closed.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(CaseClosureEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(CaseClosureEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Create]
    private async Task Create(Guid caseId, [Inject] ICaseDal cases, [Inject] ICaseStatusDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<CaseTagList> tagsPortal)
    {
        await using var session = await sessions.BeginAsync();
        var c = await cases.GetAsync(caseId);
        var status = c is null ? null : await dal.GetAsync(caseId);
        if (c is null || status is null || !c.CanEdit)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
        }
        if (c.Status != "open")
            throw new ChangeRefusedException("The case is already closed.");
        var paperClosure = c.BackEntered && !c.StatusHistory.Any(h => h.ToStatus == "closed");
        var closesNow = paperClosure || !status.ClosureNeedsApproval || status.CanDecide;
        if (!closesNow && status.ClosureRequests.Any(r => r.Decision is null))
            throw new ChangeRefusedException("A closure request is already waiting for a Director.");
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(CaseNumberProperty, c.Number);
        LoadProperty(ClosingCategoryIdProperty, c.CurrentCategoryId);
        LoadProperty(RemoveTagIdsProperty, string.Empty);
        LoadProperty(TagsProperty, await tagsPortal.FetchChildAsync(status.Tags.Where(t => t.RemovedAt is null).ToList()));
        LoadProperty(ClosesNowProperty, closesNow);
        LoadProperty(BackEnteredProperty, paperClosure);
        LoadProperty(ClosedOnProperty, null);
        LoadProperty(CurrentCategoryIdProperty, c.CurrentCategoryId);
        LoadProperty(CurrentCategoryProperty, c.CurrentCategory);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
            Detail: "closure request"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ICaseStatusDal dal)
    {
        var result = await dal.RequestClosureAsync(new ClosureRequestData(ReadProperty(CaseIdProperty), ReadProperty(ReasonProperty),
            ReadProperty(ClosingCategoryIdProperty) ?? Guid.Empty, RemovedTags,
            ReadProperty(BackEnteredProperty) && ReadProperty(ClosedOnProperty) is { } closedOn ? DateOnly.FromDateTime(closedOn) : null));
        LoadProperty(ClosedProperty, result.Closed);
    }
}
