using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Retention;

/// <summary>
/// The retention periods (RET-1): one for each kind of record, and for closed cases one for all
/// closing categories with an optional period of its own for each. The Administrator sets them as
/// MCM's policy says; Directors read them. A kind with no period is kept indefinitely.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RetentionPolicyEdit : BusinessBase<RetentionPolicyEdit>
{
    public partial RetentionPeriodList Periods { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(RetentionPolicyEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator, McmRoles.Director));
        BusinessRules.AddRule(typeof(RetentionPolicyEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    [Fetch]
    private async Task Fetch([Inject] IRetentionDal dal, [Inject] IChildDataPortal<RetentionPeriodList> periodsPortal)
    {
        var rows = await dal.GetPolicyAsync()
            ?? throw new Csla.Security.SecurityException("The retention periods are for the Administrator and Directors.");
        LoadProperty(PeriodsProperty, await periodsPortal.FetchChildAsync(rows));
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        await FieldManager.UpdateChildrenAsync();
        await session.CommitAsync();
    }
}

/// <summary>One retention period: a kind of record, or closed cases with one closing category.</summary>
[CslaImplementProperties]
public partial class RetentionPeriodEdit : BusinessBase<RetentionPeriodEdit>
{
    public partial string RecordKind { get; private set; }

    public partial Guid? ClosingCategoryId { get; private set; }

    /// <summary>The kind of record in plain words, or the closing category.</summary>
    public partial string Label { get; private set; }

    public partial bool CategoryRetired { get; private set; }

    [Display(Name = "Years")]
    public partial int? Years { get; set; }

    /// <summary>destroy or statistics (RET-8); closed cases are always reduced to statistics.</summary>
    [Display(Name = "Then")]
    public partial string Action { get; set; }

    /// <summary>
    /// Whether the action can be chosen: only for inquiries and tips. Closed cases are always
    /// reduced to statistics (RET-8); team records have nothing the reports count, so they are destroyed.
    /// </summary>
    public bool CanChooseAction => RecordKind is RetentionKinds.Inquiry or RetentionKinds.Tip;

    /// <summary>A closing category's own period, which takes the place of the period for all closed cases.</summary>
    public bool IsCategory => ClosingCategoryId is not null;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new YearsRule(YearsProperty));
        BusinessRules.AddRule(new ActionRule(ActionProperty, RecordKindProperty));
    }

    [FetchChild]
    private async Task FetchChild(RetentionPeriodData data)
    {
        LoadProperty(RecordKindProperty, data.RecordKind);
        LoadProperty(ClosingCategoryIdProperty, data.ClosingCategoryId);
        LoadProperty(LabelProperty, data.ClosingCategoryId is null ? RetentionText.KindPlural(data.RecordKind) : data.CategoryName ?? "");
        LoadProperty(CategoryRetiredProperty, data.CategoryRetired);
        LoadProperty(YearsProperty, data.Years);
        LoadProperty(ActionProperty, data.Action);
        await BusinessRules.CheckRulesAsync();
    }

    [UpdateChild]
    private async Task UpdateChild([Inject] IRetentionDal dal)
        => await dal.SavePolicyAsync([new RetentionPeriodData(ReadProperty(RecordKindProperty), ReadProperty(ClosingCategoryIdProperty),
            null, false, ReadProperty(YearsProperty), ReadProperty(ActionProperty))]);

    private sealed class YearsRule : BusinessRule
    {
        public YearsRule(Csla.Core.IPropertyInfo primary)
            : base(primary) => InputProperties.Add(primary);

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues.TryGetValue(PrimaryProperty!, out var v) && v is int years
                && years is < 1 or > RetentionKinds.MaxYears)
                context.AddErrorResult($"A period is from 1 to {RetentionKinds.MaxYears} years; leave it empty to keep these records indefinitely.");
        }
    }

    private sealed class ActionRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _kind;

        public ActionRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo kind)
            : base(primary)
        {
            _kind = kind;
            InputProperties.Add(primary);
            InputProperties.Add(kind);
        }

        protected override void Execute(IRuleContext context)
        {
            context.InputPropertyValues.TryGetValue(PrimaryProperty!, out var v);
            context.InputPropertyValues.TryGetValue(_kind, out var k);
            if (v is not (RetentionKinds.Destroy or RetentionKinds.Statistics))
                context.AddErrorResult("Choose destroy or reduce to statistics.");
            else if (k is RetentionKinds.Screening or RetentionKinds.Reference or RetentionKinds.Incident or RetentionKinds.Training
                     && v is not RetentionKinds.Destroy)
                context.AddErrorResult("A team member's records have nothing the reports count, so they are destroyed.");
        }
    }
}

public partial class RetentionPeriodList : BusinessListBase<RetentionPeriodList, RetentionPeriodEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<RetentionPeriodData> rows, [Inject] IChildDataPortal<RetentionPeriodEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
        // The rows are fixed: one per kind of record and closing category.
        AllowNew = false;
        AllowRemove = false;
    }
}

/// <summary>
/// The retention review (RET-2; Directors): records past their period, with what holds them, and
/// the legal holds in place (RET-4). Opening it is logged, naming the records it lists.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RetentionReview : ReadOnlyBase<RetentionReview>
{
    public partial RetentionDueList Due { get; private set; }
    public partial LegalHoldList Holds { get; private set; }

    /// <summary>Records past their period that this Director can't see (TEAM-11).</summary>
    public partial int Hidden { get; private set; }

    /// <summary>Legal holds on records this Director can't see.</summary>
    public partial int HiddenHolds { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RetentionReview), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch([Inject] IRetentionDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<RetentionDueList> duePortal, [Inject] IChildDataPortal<LegalHoldList> holdsPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetReviewAsync()
            ?? throw new Csla.Security.SecurityException("The retention review is for Directors.");
        LoadProperty(DueProperty, await duePortal.FetchChildAsync(data.Due));
        LoadProperty(HoldsProperty, await holdsPortal.FetchChildAsync(data.Holds));
        LoadProperty(HiddenProperty, data.Hidden);
        LoadProperty(HiddenHoldsProperty, data.HiddenHolds);
        // One entry per kind of record, so each record's access report (AUD-9) shows the review.
        var listed = data.Due.Select(d => (Kind: d.RecordKind == RetentionKinds.Tip ? RetentionKinds.Inquiry : d.RecordKind, d.RecordId))
            .Concat(data.Holds.Select(h => (Kind: h.RecordKind, h.RecordId)))
            .Distinct()
            .GroupBy(r => r.Kind)
            .ToList();
        if (listed.Count == 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, Detail: "retention review"));
        foreach (var kind in listed)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: kind.Key,
                RecordIds: [.. kind.Select(r => r.RecordId)], Detail: "retention review"));
        await session.CommitAsync();
    }
}

/// <summary>A record past its retention period (RET-2).</summary>
[CslaImplementProperties]
public partial class RetentionDueInfo : ReadOnlyBase<RetentionDueInfo>
{
    public partial string RecordKind { get; private set; }
    public partial Guid RecordId { get; private set; }
    public partial string Label { get; private set; }
    public partial Guid? PersonId { get; private set; }

    /// <summary>When its clock started: the day it closed, or a team member's record's date or last day on the team.</summary>
    public partial DateTime ClockOn { get; private set; }
    public partial DateTime DueOn { get; private set; }
    public partial string Action { get; private set; }

    /// <summary>Why it is held automatically (RET-4), or null.</summary>
    public partial string? AutomaticHold { get; private set; }
    public partial Guid? LegalHoldId { get; private set; }
    public partial string? LegalHoldReason { get; private set; }

    /// <summary>Its files that stay because a kept record also links them (RET-5).</summary>
    public partial int FilesKept { get; private set; }

    public bool IsHeld => AutomaticHold is not null || LegalHoldId is not null;

    /// <summary>A Director can approve applying the policy to it now: it isn't held (RET-4).</summary>
    public bool CanApply => !IsHeld;

    /// <summary>Where the record opens, or null when it has no page of its own.</summary>
    public string? Link => RetentionText.Link(RecordKind, RecordId, PersonId);

    [FetchChild]
    private void FetchChild(RetentionDueData data)
    {
        LoadProperty(RecordKindProperty, data.RecordKind);
        LoadProperty(RecordIdProperty, data.RecordId);
        LoadProperty(LabelProperty, data.Label);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(ClockOnProperty, data.ClockOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(DueOnProperty, data.DueOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ActionProperty, data.Action);
        LoadProperty(AutomaticHoldProperty, data.AutomaticHold);
        LoadProperty(LegalHoldIdProperty, data.LegalHoldId);
        LoadProperty(LegalHoldReasonProperty, data.LegalHoldReason);
        LoadProperty(FilesKeptProperty, data.FilesKept);
    }
}

public partial class RetentionDueList : ReadOnlyListBase<RetentionDueList, RetentionDueInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<RetentionDueData> rows, [Inject] IChildDataPortal<RetentionDueInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A legal hold in place (RET-4).</summary>
[CslaImplementProperties]
public partial class LegalHoldInfo : ReadOnlyBase<LegalHoldInfo>
{
    public partial Guid Id { get; private set; }
    public partial string RecordKind { get; private set; }
    public partial Guid RecordId { get; private set; }
    public partial string Label { get; private set; }
    public partial Guid? PersonId { get; private set; }
    public partial string Reason { get; private set; }
    public partial DateTimeOffset PlacedAt { get; private set; }
    public partial string PlacedBy { get; private set; }

    public string? Link => RetentionText.Link(RecordKind, RecordId, PersonId);

    [FetchChild]
    private void FetchChild(LegalHoldData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(RecordKindProperty, data.RecordKind);
        LoadProperty(RecordIdProperty, data.RecordId);
        LoadProperty(LabelProperty, data.Label);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(PlacedAtProperty, data.PlacedAt);
        LoadProperty(PlacedByProperty, data.PlacedBy);
    }
}

public partial class LegalHoldList : ReadOnlyListBase<LegalHoldList, LegalHoldInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<LegalHoldData> rows, [Inject] IChildDataPortal<LegalHoldInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A Director places a legal hold on a record (RET-4), or releases one.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class LegalHoldCommand : CommandBase<LegalHoldCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(LegalHoldCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Places a hold on <paramref name="recordId"/>.</summary>
    [Execute]
    private async Task Execute(Guid recordId, string reason, [Inject] IRetentionDal dal)
    {
        await dal.PlaceHoldAsync(recordId, reason);
        LoadProperty(DoneProperty, true);
    }

    /// <summary>Releases the hold <paramref name="holdId"/>.</summary>
    [Execute]
    private async Task Execute(Guid holdId, string? releaseReason, bool release, [Inject] IRetentionDal dal)
    {
        if (!release)
            throw new ArgumentException("Pass true to release the hold.", nameof(release));
        await dal.ReleaseHoldAsync(holdId, releaseReason);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>
/// A Director applies the retention policy to records past their period (RET-2, RET-3, RET-8):
/// closed cases reduced to statistics, inquiries and tips destroyed or reduced, team records
/// destroyed. Permanent, checked again record by record in the database, all or none.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RetentionApplyCommand : CommandBase<RetentionApplyCommand>
{
    public partial int Applied { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RetentionApplyCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>
    /// Applies the policy to <paramref name="recordIds"/>; <paramref name="actions"/> holds, for each,
    /// the action (destroy or statistics) the Director confirmed, so a policy changed since is refused.
    /// </summary>
    [Execute]
    private async Task Execute(Guid[] recordIds, string[] actions, [Inject] IRetentionDal dal)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        ArgumentNullException.ThrowIfNull(actions);
        if (recordIds.Length == 0)
            throw new ChangeRefusedException("Choose the records to apply the policy to.");
        if (actions.Length != recordIds.Length)
            throw new ArgumentException("Give the confirmed action for each record.", nameof(actions));
        LoadProperty(AppliedProperty, await dal.ApplyAsync(recordIds, actions));
    }
}

/// <summary>Retention words for the screens.</summary>
public static class RetentionText
{
    public static string KindPlural(string kind) => kind switch
    {
        RetentionKinds.Case => "Closed cases",
        RetentionKinds.Inquiry => "Inquiries that didn't become a case",
        RetentionKinds.Tip => "Tips not attached to a case",
        RetentionKinds.Screening => "Team members' screenings",
        RetentionKinds.Reference => "Team members' reference letters",
        RetentionKinds.Incident => "Team members' incidents and reprimands",
        RetentionKinds.Training => "Team members' training records",
        _ => kind,
    };

    /// <summary>When a kind's clock starts, for the settings page.</summary>
    public static string ClockStarts(string kind) => kind switch
    {
        RetentionKinds.Case => "from the day the case last closed",
        RetentionKinds.Inquiry or RetentionKinds.Tip => "from the day it closed",
        _ => "from its own date or the end of the person's last team position, whichever is later; never while they hold one",
    };

    public static string ActionName(string action) => action switch
    {
        RetentionKinds.Statistics => "Reduce to statistics",
        RetentionKinds.Destroy => "Destroy",
        _ => action,
    };

    public static string? Link(string kind, Guid recordId, Guid? personId) => kind switch
    {
        RetentionKinds.Case => $"cases/{recordId}",
        RetentionKinds.Inquiry or RetentionKinds.Tip => $"inquiries/{recordId}",
        _ when personId is { } p => $"people/{p}",
        _ => null,
    };
}
