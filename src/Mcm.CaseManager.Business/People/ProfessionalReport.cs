using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// PRO-3: the professional contact report, for Directors. It names people and lists case numbers,
// so it is not a de-identified report; every run is logged against everyone and every case named.

/// <summary>A line of the report: a professional, an organization, or a total by type or kind.</summary>
[CslaImplementProperties]
public partial class ProfessionalReportLine : ReadOnlyBase<ProfessionalReportLine>
{
    /// <summary>One of <see cref="ProfessionalReportRowKinds"/>.</summary>
    public partial string Kind { get; private set; }

    public partial Guid? Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Detail { get; private set; }
    public partial int Members { get; private set; }
    public partial int Contacts { get; private set; }
    public partial int Cases { get; private set; }
    public partial DateTime? First { get; private set; }
    public partial DateTime? Last { get; private set; }
    public partial string? CaseNumbers { get; private set; }

    [FetchChild]
    private void FetchChild(ProfessionalReportRow data)
    {
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DetailProperty, data.Detail);
        LoadProperty(MembersProperty, data.Members);
        LoadProperty(ContactsProperty, data.Contacts);
        LoadProperty(CasesProperty, data.Cases);
        LoadProperty(FirstProperty, data.First?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(LastProperty, data.Last?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(CaseNumbersProperty, data.CaseNumbers);
    }
}

public partial class ProfessionalReportLineList : ReadOnlyListBase<ProfessionalReportLineList, ProfessionalReportLine>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ProfessionalReportRow> rows, [Inject] IChildDataPortal<ProfessionalReportLine> childPortal)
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
/// PRO-3: for each professional and each organization, the contacts (PRO-2), the cases they are
/// on, the first and last contact and the case numbers; totals by professional type and
/// organization kind; filtered by period, type, kind and organization. Directors only.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ProfessionalContactReport : ReadOnlyBase<ProfessionalContactReport>
{
    /// <summary>The longest period one run covers.</summary>
    public const int MaxDays = 3660;

    public partial DateTime From { get; private set; }
    public partial DateTime To { get; private set; }
    public partial ProfessionalReportLineList Lines { get; private set; }

    /// <summary>The filter choices: every professional type and organization, retired ones marked.</summary>
    public partial ConnectionChoiceList Types { get; private set; }
    public partial ConnectionChoiceList Organizations { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ProfessionalContactReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(DateTime from, DateTime to, Guid? professionalTypeId, string? organizationKind, Guid? organizationId,
        [Inject] IProfessionalReportDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<ProfessionalReportLineList> linesPortal,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        var start = DateOnly.FromDateTime(from);
        var end = DateOnly.FromDateTime(to);
        if (end < start)
            throw new ChangeRefusedException("The period ends before it starts.");
        if (end.DayNumber - start.DayNumber > MaxDays)
            throw new ChangeRefusedException("Choose a period of at most ten years.");
        if (organizationKind is { Length: > 0 } && !OrganizationKinds.IsValid(organizationKind))
            throw new ChangeRefusedException("Choose a kind of organization from the list.");

        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(new ProfessionalReportCriteria(start, end, professionalTypeId,
                string.IsNullOrEmpty(organizationKind) ? null : organizationKind, organizationId))
            ?? throw new RecordNotFoundException("This report is for Directors.");
        LoadProperty(FromProperty, start.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ToProperty, end.ToDateTime(TimeOnly.MinValue));
        LoadProperty(LinesProperty, await linesPortal.FetchChildAsync(data.Rows));
        LoadProperty(TypesProperty, await choicePortal.FetchChildAsync(data.Types));
        LoadProperty(OrganizationsProperty, await choicePortal.FetchChildAsync(data.Organizations));
        // Names people and case numbers: logged against every person, organization (its own line,
        // or one a professional's connections name) and case in it, one entry for each kind of
        // record; a run that names nothing is logged once.
        var detail = $"professional contact report {start:yyyy-MM-dd} to {end:yyyy-MM-dd}";
        var named = new (string RecordType, Guid[] Ids)[]
        {
            ("person", [.. data.Rows.Where(r => r.Kind == ProfessionalReportRowKinds.Professional && r.Id is not null).Select(r => r.Id!.Value)]),
            ("organization", [.. data.Rows.SelectMany(r => r.OrganizationIds).Distinct()]),
            ("case", [.. data.Rows.SelectMany(r => r.CaseIds).Distinct()]),
        };
        if (named.All(n => n.Ids.Length == 0))
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: "professional", Detail: detail));
        foreach (var (recordType, ids) in named.Where(n => n.Ids.Length > 0))
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Report, RecordType: recordType, RecordIds: ids, Detail: detail));
        await session.CommitAsync();
    }
}
