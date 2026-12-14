using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>One case in a list: only what a list shows.</summary>
[CslaImplementProperties]
public partial class CaseSummaryInfo : ReadOnlyBase<CaseSummaryInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Number { get; private set; }
    public partial string Status { get; private set; }
    public partial DateTimeOffset OpenedAt { get; private set; }
    public partial DateTimeOffset? ClosedAt { get; private set; }
    public partial string? LeadDisplayName { get; private set; }

    /// <summary>Whether the current user may edit the case (Director or an edit assignment).</summary>
    public partial bool CanEdit { get; private set; }

    [FetchChild]
    private void FetchChild(CaseSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(OpenedAtProperty, data.OpenedAt);
        LoadProperty(ClosedAtProperty, data.ClosedAt);
        LoadProperty(LeadDisplayNameProperty, data.LeadDisplayName);
        LoadProperty(CanEditProperty, data.CanEdit);
    }
}
