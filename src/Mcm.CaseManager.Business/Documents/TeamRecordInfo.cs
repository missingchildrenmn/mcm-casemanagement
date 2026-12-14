using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Documents;

/// <summary>
/// A team member's training, screening or reference, as the page of its files shows it: what it
/// is, whose it is, and whether the user may add files. A training's is seen by Directors and the
/// person (TEAM-14); a screening's or reference's by Directors only (TEAM-18, TEAM-22). Checked in
/// SQL; access-logged.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TeamRecordInfo : ReadOnlyBase<TeamRecordInfo>
{
    public partial string Kind { get; private set; }
    public partial Guid Id { get; private set; }
    public partial string Label { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial bool CanAddFiles { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TeamRecordInfo), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(string kind, Guid id, [Inject] IDocumentDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        if (!RecordRef.IsTeamKind(kind) || kind is RecordRef.Consent or RecordRef.Publicity)
            throw new ArgumentException("A training, screening or reference is needed.", nameof(kind));
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetTeamRecordAsync(new RecordRef(kind, id));
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: kind, RecordIds: [id],
                Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This record doesn't exist, or you can't see it.");
        }
        LoadProperty(KindProperty, kind);
        LoadProperty(IdProperty, id);
        LoadProperty(LabelProperty, data.Label);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(CanAddFilesProperty, data.CanAddFiles);
        // An incident's view names only the incident, so a Director on the team can't find views
        // of their own incidents by searching for their person id (TEAM-27). The person's access
        // report still finds it through the incident.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: kind,
            RecordIds: kind == RecordRef.Incident ? [id] : [id, data.PersonId]));
        await session.CommitAsync();
    }
}
