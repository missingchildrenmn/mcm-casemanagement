using System.Globalization;
using System.Text;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

/// <summary>One position and the trainings it requires (TEAM-16).</summary>
[CslaImplementProperties]
public partial class PositionRequirementsInfo : ReadOnlyBase<PositionRequirementsInfo>
{
    public partial Guid AffiliationTypeId { get; private set; }
    public partial string PositionName { get; private set; }
    public partial bool IsTeam { get; private set; }
    public partial bool Retired { get; private set; }
    public partial List<Guid> TrainingTypeIds { get; private set; }

    [FetchChild]
    private void FetchChild(PositionRequirementsData data)
    {
        LoadProperty(AffiliationTypeIdProperty, data.AffiliationTypeId);
        LoadProperty(PositionNameProperty, data.PositionName);
        LoadProperty(IsTeamProperty, data.IsTeam);
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(TrainingTypeIdsProperty, data.TrainingTypeIds.ToList());
    }
}

/// <summary>Every position with its required trainings, for Directors (TEAM-16).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PositionRequirementsList : ReadOnlyListBase<PositionRequirementsList, PositionRequirementsInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PositionRequirementsList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch([Inject] ITrainingDal dal, [Inject] IChildDataPortal<PositionRequirementsInfo> childPortal)
    {
        var rows = await dal.ListRequirementsAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Sets a position's required trainings (TEAM-16); Directors only, checked again in SQL.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class SetPositionRequirementsCommand : CommandBase<SetPositionRequirementsCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(SetPositionRequirementsCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <param name="trainingTypeIds">The trainings the position requires, comma-separated.</param>
    [Execute]
    private async Task Execute(Guid affiliationTypeId, string trainingTypeIds, [Inject] ITrainingDal dal)
    {
        var ids = (trainingTypeIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Guid.Parse)
            .ToList();
        await dal.SetRequirementsAsync(affiliationTypeId, ids);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>One row of the compliance report (TEAM-24).</summary>
[CslaImplementProperties]
public partial class ComplianceInfo : ReadOnlyBase<ComplianceInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial string PositionName { get; private set; }
    public partial string TrainingName { get; private set; }
    public partial string Status { get; private set; }
    public partial DateTime? CompletedOn { get; private set; }
    public partial DateTime? ExpiresOn { get; private set; }
    public partial bool PersonInCompliance { get; private set; }

    [FetchChild]
    private void FetchChild(ComplianceRowData data)
    {
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(PositionNameProperty, data.PositionName);
        LoadProperty(TrainingNameProperty, data.TrainingName);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(CompletedOnProperty, data.CompletedOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ExpiresOnProperty, data.ExpiresOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(PersonInComplianceProperty, data.PersonInCompliance);
    }
}

/// <summary>
/// The compliance report for Directors (TEAM-24): each current position's required trainings,
/// marked current, expiring soon, expired or missing, and whether the person is in compliance.
/// Access-logged as a report, or as an export when exported.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ComplianceReport : ReadOnlyListBase<ComplianceReport, ComplianceInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ComplianceReport), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    /// <param name="affiliationTypeId">A position, or <see cref="Guid.Empty"/> for all.</param>
    /// <param name="name">Part of a name, or empty.</param>
    /// <param name="status">A <see cref="TrainingStatus"/>, or empty for any.</param>
    /// <param name="compliance">"in", "out" or empty for both.</param>
    /// <param name="forExport">Logged as an export; needs the Export permission (ADM-3).</param>
    [Fetch]
    private async Task Fetch(
        Guid affiliationTypeId,
        string name,
        string status,
        string compliance,
        bool forExport,
        [Inject] ITrainingDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] ApplicationContext applicationContext,
        [Inject] IChildDataPortal<ComplianceInfo> childPortal)
    {
        if (forExport && !McmPermissions.Has(applicationContext.Principal, McmPermissions.Export))
            throw new Csla.Security.SecurityException("Exporting needs the Export permission.");
        await using var session = await sessions.BeginAsync();
        var rows = await dal.GetComplianceAsync(new ComplianceCriteria(
            affiliationTypeId == Guid.Empty ? null : affiliationTypeId,
            string.IsNullOrWhiteSpace(name) ? null : name,
            string.IsNullOrEmpty(status) ? null : status,
            compliance switch { "in" => true, "out" => false, _ => null }));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(
            forExport ? AccessAction.Export : AccessAction.Report, RecordType: "person",
            RecordIds: [.. rows.Select(r => r.PersonId).Distinct()],
            Detail: $"compliance report: position {affiliationTypeId}, status {(string.IsNullOrEmpty(status) ? "any" : status)}, compliance {(string.IsNullOrEmpty(compliance) ? "any" : compliance)}, name {(string.IsNullOrWhiteSpace(name) ? "none" : "given")}"));
        await session.CommitAsync();
    }

    /// <summary>The report as CSV (RFC 4180), with a header row.</summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("Person,Position,Training or certification,Status,Completed,Expires,Person in compliance\r\n");
        foreach (var r in this)
        {
            csv.Append(Field(r.PersonName)).Append(',')
               .Append(Field(r.PositionName)).Append(',')
               .Append(Field(r.TrainingName)).Append(',')
               .Append(Field(TrainingText.Status(r.Status))).Append(',')
               .Append(r.CompletedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
               .Append(r.ExpiresOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
               .Append(r.PersonInCompliance ? "Yes" : "No").Append("\r\n");
        }
        return csv.ToString();
    }

    /// <summary>Quotes a field, and stops a spreadsheet from reading it as a formula.</summary>
    private static string Field(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

/// <summary>A certification expiring soon or expired, for My work (TEAM-15).</summary>
[CslaImplementProperties]
public partial class ExpiringTrainingInfo : ReadOnlyBase<ExpiringTrainingInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }
    public partial string TrainingName { get; private set; }
    public partial DateTime ExpiresOn { get; private set; }
    public partial string Status { get; private set; }

    /// <summary>certification, or screening (Directors only, TEAM-20).</summary>
    public partial string Kind { get; private set; }

    [FetchChild]
    private void FetchChild(ExpiringTrainingData data)
    {
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(TrainingNameProperty, data.TrainingName);
        LoadProperty(ExpiresOnProperty, data.ExpiresOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(KindProperty, data.Kind);
    }
}

/// <summary>
/// Certifications expiring within the reminder period or expired (TEAM-15): everyone's still in
/// a position for a Director, the user's own for anyone else; for a Director, screenings too
/// (TEAM-20). Access-logged when not empty.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ExpiringTrainingList : ReadOnlyListBase<ExpiringTrainingList, ExpiringTrainingInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ExpiringTrainingList), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    [Fetch]
    private async Task Fetch(
        [Inject] ITrainingDal dal,
        [Inject] IScreeningDal screenings,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ExpiringTrainingInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        // Still renewable first, soonest first; then the expired, most recent first.
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        var rows = (await dal.ListExpiringAsync()).Concat(await screenings.ListExpiringAsync())
            .OrderBy(r => r.Status == TrainingStatus.Expired)
            .ThenBy(r => Math.Abs(r.ExpiresOn.DayNumber - today.DayNumber))
            .ThenBy(r => r.PersonName, StringComparer.CurrentCulture)
            .ToList();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.Report, RecordType: "person", RecordIds: [.. rows.Select(r => r.PersonId).Distinct()],
                Detail: "expiring certifications and screenings"));
        await session.CommitAsync();
    }
}
