using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>One case a tip is attached to.</summary>
[CslaImplementProperties]
public partial class TipCaseInfo : ReadOnlyBase<TipCaseInfo>
{
    public partial Guid CaseId { get; private set; }
    public partial string Number { get; private set; }
    public partial bool IsOpen { get; private set; }
    public partial string? AttachedByName { get; private set; }
    public partial DateTimeOffset AttachedAt { get; private set; }

    /// <summary>The user may open the case.</summary>
    public partial bool CanSee { get; private set; }

    public partial bool CanDetach { get; private set; }

    [FetchChild]
    private void FetchChild(TipCaseData data)
    {
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(IsOpenProperty, data.Status == "open");
        LoadProperty(AttachedByNameProperty, data.AttachedByName);
        LoadProperty(AttachedAtProperty, data.AttachedAt);
        LoadProperty(CanSeeProperty, data.CanSee);
        LoadProperty(CanDetachProperty, data.CanDetach);
    }
}

public partial class TipCaseList : ReadOnlyListBase<TipCaseList, TipCaseInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<TipCaseData> rows, [Inject] IChildDataPortal<TipCaseInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// The cases a tip is attached to (TIP-5, TIP-13): those the user may see (and, during the
/// tip's window, those they may detach it from), and how many others there are.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TipCases : ReadOnlyBase<TipCases>
{
    public partial Guid TipId { get; private set; }

    /// <summary>Within the tip's intake window (TIP-12): the intake team may attach it to any case.</summary>
    public partial bool InWindow { get; private set; }

    public partial TipCaseList Cases { get; private set; }

    /// <summary>Cases it is attached to that the user can't see: "ask a Director".</summary>
    public partial int OtherCases { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TipCases), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid tipId, [Inject] ITipCaseDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<TipCaseList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(tipId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "inquiry", RecordIds: [tipId],
                Detail: "tip's cases"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This tip doesn't exist, or you can't see it.");
        }
        LoadProperty(TipIdProperty, tipId);
        LoadProperty(InWindowProperty, data.InWindow);
        LoadProperty(CasesProperty, await listPortal.FetchChildAsync(data.Cases));
        LoadProperty(OtherCasesProperty, data.OtherCases);
        // Numbers of cases the user can't open, shown so they may undo an attachment, are a lookup (CASE-11).
        var unseen = data.Cases.Where(c => !c.CanSee).Select(c => c.CaseId).ToList();
        if (unseen.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case", RecordIds: unseen,
                Detail: $"tip's cases: tip {tipId}"));
        await session.CommitAsync();
    }
}

/// <summary>Attaches a tip to a case, or detaches it (TIP-5, TIP-8); the data layer decides who may.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TipCaseCommand : CommandBase<TipCaseCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TipCaseCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));

    [Execute]
    private async Task Execute(Guid tipId, Guid caseId, bool attach, [Inject] ITipCaseDal dal)
    {
        if (attach)
            await dal.AttachAsync(tipId, caseId);
        else
            await dal.DetachAsync(tipId, caseId);
        LoadProperty(DoneProperty, true);
    }
}
