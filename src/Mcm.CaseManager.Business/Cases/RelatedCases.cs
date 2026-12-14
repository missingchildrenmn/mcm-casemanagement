using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Related cases (LINK-4): linked by a Director with a reason. Each case's team sees the other's
// number and lead, never its contents (LINK-5). Checked again in SQL.

/// <summary>A case related to the one shown.</summary>
[CslaImplementProperties]
public partial class RelatedCaseInfo : ReadOnlyBase<RelatedCaseInfo>
{
    public partial Guid LinkId { get; private set; }
    public partial Guid OtherCaseId { get; private set; }
    public partial string OtherNumber { get; private set; }
    public partial bool OtherIsOpen { get; private set; }
    public partial string? OtherLead { get; private set; }

    /// <summary>Whether the user may open the other case.</summary>
    public partial bool CanSee { get; private set; }

    /// <summary>Directors only.</summary>
    public partial string? Reason { get; private set; }

    public partial string? LinkedByName { get; private set; }
    public partial DateTime LinkedAt { get; private set; }

    [FetchChild]
    private void FetchChild(RelatedCaseData data)
    {
        LoadProperty(LinkIdProperty, data.LinkId);
        LoadProperty(OtherCaseIdProperty, data.OtherCaseId);
        LoadProperty(OtherNumberProperty, data.OtherNumber);
        LoadProperty(OtherIsOpenProperty, data.OtherIsOpen);
        LoadProperty(OtherLeadProperty, data.OtherLead);
        LoadProperty(CanSeeProperty, data.CanSee);
        LoadProperty(ReasonProperty, data.Reason);
        LoadProperty(LinkedByNameProperty, data.LinkedByName);
        LoadProperty(LinkedAtProperty, data.LinkedAt.UtcDateTime);
    }
}

public partial class RelatedCaseList : ReadOnlyListBase<RelatedCaseList, RelatedCaseInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<RelatedCaseData> rows, [Inject] IChildDataPortal<RelatedCaseInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A case's related cases, for the case page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RelatedCases : ReadOnlyBase<RelatedCases>
{
    public partial Guid CaseId { get; private set; }

    /// <summary>Whether the user may link and unlink (a Director).</summary>
    public partial bool CanLink { get; private set; }

    public partial RelatedCaseList Links { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RelatedCases), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid caseId, [Inject] IRelatedCaseDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<RelatedCaseList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListAsync(caseId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't see it.");
        }
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(CanLinkProperty, data.CanLink);
        LoadProperty(LinksProperty, await listPortal.FetchChildAsync(data.Links));
        // The other cases' numbers and leads are shown, as a case lookup shows them.
        if (data.Links.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case",
                RecordIds: [.. data.Links.Select(l => l.OtherCaseId)], CaseId: caseId, Detail: "related cases"));
        await session.CommitAsync();
    }
}

/// <summary>A Director links a case to another as related (LINK-4), or unlinks them.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RelatedCaseCommand : CommandBase<RelatedCaseCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RelatedCaseCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Links <paramref name="caseId"/> to the case numbered <paramref name="otherNumber"/>.</summary>
    [Execute]
    private async Task Execute(Guid caseId, string otherNumber, string reason, [Inject] IRelatedCaseDal dal)
    {
        await dal.LinkAsync(caseId, otherNumber, reason);
        LoadProperty(DoneProperty, true);
    }

    /// <summary>Unlinks the link <paramref name="linkId"/> on <paramref name="caseId"/>.</summary>
    [Execute]
    private async Task Execute(Guid caseId, Guid linkId, string? note, [Inject] IRelatedCaseDal dal)
    {
        await dal.UnlinkAsync(caseId, linkId, note);
        LoadProperty(DoneProperty, true);
    }
}
