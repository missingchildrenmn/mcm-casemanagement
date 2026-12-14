using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>A case's tip contact as the lookup shows them (CASE-31).</summary>
[CslaImplementProperties]
public partial class TipContactInfo : ReadOnlyBase<TipContactInfo>
{
    public partial string Name { get; private set; }
    public partial string? Organization { get; private set; }
    public partial string? Title { get; private set; }

    /// <summary>Work phone numbers and email addresses, one per line.</summary>
    public partial string WorkContacts { get; private set; }

    [FetchChild]
    private void FetchChild(TipContactData data)
    {
        LoadProperty(NameProperty, data.Name);
        LoadProperty(OrganizationProperty, data.Organization);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(WorkContactsProperty, string.Join("\n", data.WorkContacts));
    }
}

public partial class TipContactList : ReadOnlyListBase<TipContactList, TipContactInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<TipContactData> rows, [Inject] IChildDataPortal<TipContactInfo> childPortal)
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
/// One case found by the limited case lookup (CASE-11): only its number, status, subject names,
/// lead and other case workers, and tip contacts. A hidden one (a protected subject, TEAM-8)
/// shows none of these.
/// </summary>
[CslaImplementProperties]
public partial class CaseLookupInfo : ReadOnlyBase<CaseLookupInfo>
{
    /// <summary>The case, for opening it (when <see cref="CanSee"/>) or attaching to it; null when hidden.</summary>
    public partial Guid? Id { get; private set; }

    /// <summary>"A matching case exists: contact a Director", and nothing else.</summary>
    public partial bool Hidden { get; private set; }

    public partial string? Number { get; private set; }
    public partial bool IsOpen { get; private set; }
    public partial string MatchedOn { get; private set; }
    public partial string SubjectNames { get; private set; }
    public partial string? LeadName { get; private set; }
    public partial string OtherWorkers { get; private set; }
    public partial bool CanSee { get; private set; }
    public partial TipContactList TipContacts { get; private set; }

    [FetchChild]
    private async Task FetchChild(CaseLookupData data, [Inject] IChildDataPortal<TipContactList> contactPortal)
    {
        LoadProperty(IdProperty, data.Hidden ? null : data.CaseId);
        LoadProperty(HiddenProperty, data.Hidden);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(IsOpenProperty, data.Status == "open");
        LoadProperty(MatchedOnProperty, data.MatchedOn);
        LoadProperty(SubjectNamesProperty, string.Join(", ", data.SubjectNames));
        LoadProperty(LeadNameProperty, data.LeadName);
        LoadProperty(OtherWorkersProperty, string.Join(", ", data.OtherWorkers));
        LoadProperty(CanSeeProperty, data.CanSee);
        LoadProperty(TipContactsProperty, await contactPortal.FetchChildAsync(data.TipContacts));
    }
}

/// <summary>
/// The limited case lookup (CASE-11) for the intake team, case workers and Directors: by case
/// number, police case number or subject name, run by hand or from an inquiry (INQ-11). Every
/// lookup is recorded in the access log, with the cases it found.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class CaseLookup : ReadOnlyListBase<CaseLookup, CaseLookupInfo>
{
    public const int Limit = 10;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(CaseLookup), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
    }

    /// <param name="name">A subject's name to match; may be empty.</param>
    /// <param name="reference">A case number or police case number to match; may be empty.</param>
    /// <param name="automatic">Run from an inquiry's form (INQ-11), not by hand.</param>
    [Fetch]
    private async Task Fetch(
        string name,
        string reference,
        bool automatic,
        [Inject] ICaseLookupDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<CaseLookupInfo> childPortal)
    {
        name = name?.Trim() ?? string.Empty;
        reference = reference?.Trim() ?? string.Empty;
        await using var session = await sessions.BeginAsync();
        var rows = name.Length == 0 && reference.Length == 0 ? [] : await dal.LookupAsync(name, reference, Limit);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (name.Length > 0 || reference.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.CaseLookup, RecordType: "case", RecordIds: [.. rows.Select(r => r.CaseId)],
                Detail: $"{(automatic ? "automatic from inquiry" : "by hand")}: name \"{name}\", number \"{reference}\""));
        await session.CommitAsync();
    }
}
