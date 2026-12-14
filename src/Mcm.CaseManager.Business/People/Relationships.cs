using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// Standing relationships between people (PER-7), independent of any case. They feed the
// conflict-of-interest warning when a Director assigns someone to a case (TEAM-7). Client data
// about both people: seen and changed only by users who may see both people's client data
// (checked again in SQL).

/// <summary>A relationship as one person's page lists it: "parent of Alex Example".</summary>
[CslaImplementProperties]
public partial class RelationshipInfo : ReadOnlyBase<RelationshipInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid OtherPersonId { get; private set; }
    public partial string OtherName { get; private set; }

    /// <summary>What this person is to the other, such as "parent of" or "child of".</summary>
    public partial string Label { get; private set; }

    public partial string? Notes { get; private set; }

    /// <summary>PER-8: the other person's whereabouts and contact details aren't shared.</summary>
    public partial bool OtherDoNotDisclose { get; private set; }

    [FetchChild]
    private void FetchChild(RelationshipData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(OtherPersonIdProperty, data.OtherPersonId);
        LoadProperty(OtherNameProperty, data.OtherName);
        LoadProperty(LabelProperty, data.Label);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(OtherDoNotDiscloseProperty, data.OtherDoNotDisclose);
    }
}

public partial class RelationshipList : ReadOnlyListBase<RelationshipList, RelationshipInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<RelationshipData> rows, [Inject] IChildDataPortal<RelationshipInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A person's relationships, for the person page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonRelationships : ReadOnlyBase<PersonRelationships>
{
    public partial Guid PersonId { get; private set; }
    public partial RelationshipList Relationships { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PersonRelationships), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IRelationshipDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<RelationshipList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "relationships"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This person doesn't exist, or you can't see their relationships.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(RelationshipsProperty, await listPortal.FetchChildAsync(data.Relationships));
        // Each relationship names the other person too, so it shows in their access report.
        if (data.Relationships.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person",
                RecordIds: [personId, .. data.Relationships.Select(r => r.OtherPersonId).Distinct()], Detail: "relationships"));
        await session.CommitAsync();
    }
}

/// <summary>Records a relationship between two people (PER-7), or removes one.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RelationshipCommand : CommandBase<RelationshipCommand>
{
    public partial Guid Id { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RelationshipCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));

    /// <summary>Records that <paramref name="personId"/> is <paramref name="relation"/> (see <see cref="Relations"/>) <paramref name="otherPersonId"/>.</summary>
    [Execute]
    private async Task Execute(Guid personId, Guid otherPersonId, string relation, string? notes, [Inject] IRelationshipDal dal)
        => LoadProperty(IdProperty, await dal.AddAsync(personId, otherPersonId, relation, notes));

    /// <summary>Removes the relationship <paramref name="relationshipId"/> from <paramref name="personId"/>'s record.</summary>
    [Execute]
    private async Task Execute(Guid personId, Guid relationshipId, [Inject] IRelationshipDal dal)
    {
        await dal.DeleteAsync(personId, relationshipId);
        LoadProperty(IdProperty, relationshipId);
    }
}
