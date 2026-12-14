using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Assigning people to a case (CASE-8, CASE-26): Directors only, checked again in SQL.

/// <summary>
/// A case worker a Director can assign, with their skills and languages (TEAM-6) and warnings
/// that don't block the assignment: they take part in the case themselves or are related to someone who
/// does (TEAM-7, PER-7), their screening
/// isn't current (TEAM-21) or they're out of compliance for a position they hold (TEAM-25).
/// </summary>
[CslaImplementProperties]
public partial class AssignmentCandidateInfo : ReadOnlyBase<AssignmentCandidateInfo>
{
    public partial Guid UserId { get; private set; }
    public partial string Name { get; private set; }
    public partial string Skills { get; private set; }
    public partial string Languages { get; private set; }
    public partial bool IsAssigned { get; private set; }

    /// <summary>Warnings, one per line (empty when there are none).</summary>
    public partial string Warnings { get; private set; }

    public IEnumerable<string> WarningList => Warnings.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    [FetchChild]
    private void FetchChild(AssignmentCandidateData data, string warnings)
    {
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(SkillsProperty, string.Join(", ", data.Skills));
        LoadProperty(LanguagesProperty, string.Join(", ", data.Languages));
        LoadProperty(IsAssignedProperty, data.IsAssigned);
        LoadProperty(WarningsProperty, warnings);
    }
}

[DataPortalExtensions(Prefix = "Portal")]
public partial class AssignmentCandidateList : ReadOnlyListBase<AssignmentCandidateList, AssignmentCandidateInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AssignmentCandidateList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(Guid caseId, [Inject] ICaseDal cases, [Inject] IScreeningDal screenings, [Inject] ITrainingDal trainings,
        [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<AssignmentCandidateInfo> childPortal)
    {
        // One unit of work: the reads and their access-log entries share a request id (AUD-2).
        await using var session = await sessions.BeginAsync();
        var rows = await cases.ListCandidatesAsync(caseId);
        var standing = (await screenings.GetOverviewAsync(new ScreeningOverviewCriteria(null, null, null))).Rows;
        var compliance = await trainings.GetComplianceAsync(new ComplianceCriteria(null, null, null, null));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row, WarningsFor(row.PersonId, standing, compliance, row.CaseRoles, row.Relationships)));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
            Detail: "assignment choices"));
        // Each candidate's screening and compliance standing was shown: it shows in their access report.
        var people = rows.Where(r => r.PersonId is not null).Select(r => r.PersonId!.Value).ToList();
        if (people.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: people, CaseId: caseId,
                Detail: "assignment choices (skills, languages, screening and compliance)"));
        // TEAM-7: a warning names the participant a candidate is related to (PER-7).
        var related = rows.SelectMany(r => r.RelatedPersonIds).Distinct().ToList();
        if (related.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: related, CaseId: caseId,
                Detail: "assignment choices (relationships with participants)"));
        await session.CommitAsync();
    }

    /// <summary>TEAM-21 and TEAM-25 warnings for one person.</summary>
    public static string WarningsFor(Guid? personId, IReadOnlyList<ScreeningOverviewRowData> standing, IReadOnlyList<ComplianceRowData> compliance,
        IReadOnlyList<string>? caseRoles = null, IReadOnlyList<string>? relationships = null)
    {
        ArgumentNullException.ThrowIfNull(standing);
        ArgumentNullException.ThrowIfNull(compliance);
        var warnings = new List<string>();
        // TEAM-7: a possible conflict of interest, by taking part or by a relationship (PER-7) with someone who does.
        if (caseRoles is { Count: > 0 })
            warnings.Add("Takes part in this case: " + string.Join(", ", caseRoles.Select(ParticipantRoles.DisplayName)).ToLowerInvariant() + ".");
        if (relationships is { Count: > 0 })
        {
            var named = relationships.Where(r => r.Length > 0).ToList();
            if (named.Count > 0)
                warnings.Add("Related to someone in this case: " + string.Join("; ", named) + ".");
            if (named.Count < relationships.Count)
                warnings.Add(named.Count > 0
                    ? "Has another recorded relationship with someone in this case."
                    : "Has a recorded relationship with someone in this case.");
        }
        if (personId is not { } id)
        {
            warnings.Add("No team record linked to this user: screening and compliance can't be checked.");
            return string.Join('\n', warnings);
        }
        var screenings = standing.Where(r => r.PersonId == id).ToList();
        if (screenings.Count == 0 || screenings.Any(r => r.ScreeningTypeId is null))
            warnings.Add("No screening on record.");
        else if (screenings.FirstOrDefault(r => r.Standing is ScreeningStanding.Missing or ScreeningStanding.Pending
                     or ScreeningStanding.NeedsReview or ScreeningStanding.Expired) is { } notCurrent)
            warnings.Add($"Screening isn't current: {notCurrent.TypeName} is {StandingName(notCurrent.Standing)}.");
        var positions = compliance.Where(r => r.PersonId == id).ToList();
        if (positions.Count > 0 && !positions[0].PersonInCompliance)
        {
            var due = positions.Where(r => r.Status is not (TrainingStatus.Current or TrainingStatus.Expiring))
                .Select(r => $"{r.TrainingName} ({r.PositionName})").Distinct();
            warnings.Add("Out of compliance: " + string.Join(", ", due) + ".");
        }
        return string.Join('\n', warnings);
    }

    private static string StandingName(string standing) => standing switch
    {
        ScreeningStanding.NeedsReview => "waiting for review",
        _ => standing,
    };
}

/// <summary>Assigns a case worker to a case with edit or read-only access (CASE-8), optionally as the lead (CASE-26).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class AssignCaseWorkerCommand : CommandBase<AssignCaseWorkerCommand>
{
    public partial Guid AssignmentId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AssignCaseWorkerCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid caseId, Guid userId, string access, bool makeLead, [Inject] ICaseDal dal)
        => LoadProperty(AssignmentIdProperty, await dal.AssignAsync(caseId, userId, access, makeLead));
}

/// <summary>
/// Ends an assignment, keeping it in the case's history (CASE-8). Ending the lead of an open
/// case names the new lead in the same step (CASE-26).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class EndAssignmentCommand : CommandBase<EndAssignmentCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(EndAssignmentCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <param name="newLeadAssignmentId">Guid.Empty for none.</param>
    [Execute]
    private async Task Execute(Guid caseId, Guid assignmentId, Guid newLeadAssignmentId, [Inject] ICaseDal dal)
    {
        await dal.EndAssignmentAsync(caseId, assignmentId, newLeadAssignmentId == Guid.Empty ? null : newLeadAssignmentId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Makes an assignment the case's lead contact (CASE-26).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class SetLeadCommand : CommandBase<SetLeadCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(SetLeadCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid caseId, Guid assignmentId, [Inject] ICaseDal dal)
    {
        await dal.SetLeadAsync(caseId, assignmentId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Changes an assignment between edit and read-only access (CASE-8).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class SetAssignmentAccessCommand : CommandBase<SetAssignmentAccessCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(SetAssignmentAccessCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid caseId, Guid assignmentId, string access, [Inject] ICaseDal dal)
    {
        await dal.SetAccessAsync(caseId, assignmentId, access);
        LoadProperty(DoneProperty, true);
    }
}
