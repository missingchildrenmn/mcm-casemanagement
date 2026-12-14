using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// Merging two person records that are the same person (PER-6, LINK-3). Directors only; checked
// again in SQL.

/// <summary>One of the two records, as the merge page shows it.</summary>
[CslaImplementProperties]
public partial class MergePersonInfo : ReadOnlyBase<MergePersonInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial DateTime? BirthDate { get; private set; }
    public partial int? BirthYear { get; private set; }
    public partial string OtherNames { get; private set; }
    public partial int ContactMethods { get; private set; }
    public partial string Cases { get; private set; }
    public partial int Inquiries { get; private set; }
    public partial int Files { get; private set; }
    public partial bool HasUser { get; private set; }
    public partial bool IsTeamPerson { get; private set; }

    [FetchChild]
    private void FetchChild(MergePersonData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(OtherNamesProperty, string.Join("; ", data.OtherNames));
        LoadProperty(ContactMethodsProperty, data.ContactMethods);
        LoadProperty(CasesProperty, string.Join(", ", data.Cases));
        LoadProperty(InquiriesProperty, data.Inquiries);
        LoadProperty(FilesProperty, data.Files);
        LoadProperty(HasUserProperty, data.HasUser);
        LoadProperty(IsTeamPersonProperty, data.IsTeamPerson);
    }
}

/// <summary>Two records side by side before a merge (PER-6).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MergePreview : ReadOnlyBase<MergePreview>
{
    public partial MergePersonInfo PersonA { get; private set; }
    public partial MergePersonInfo PersonB { get; private set; }

    /// <summary>The possible connection between them, if the match check found one.</summary>
    public partial Guid? CandidateId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(MergePreview), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private async Task Fetch(Guid personA, Guid personB, [Inject] IPersonMergeDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<MergePersonInfo> personPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.PreviewAsync(personA, personB);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personA, personB], Detail: "merge"));
            await session.CommitAsync();
            throw new RecordNotFoundException("One of the records doesn't exist, was already merged, or you can't merge it.");
        }
        LoadProperty(PersonAProperty, await personPortal.FetchChildAsync(data.PersonA));
        LoadProperty(PersonBProperty, await personPortal.FetchChildAsync(data.PersonB));
        LoadProperty(CandidateIdProperty, data.CandidateId);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personA, personB], Detail: "merge"));
        await session.CommitAsync();
    }
}

/// <summary>Where a merged record now lives (PER-6), so an old link still leads somewhere.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MergedInto : ReadOnlyBase<MergedInto>
{
    /// <summary>The kept record, when the user may see it.</summary>
    public partial Guid? KeptId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(MergedInto), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPersonMergeDal dal)
        => LoadProperty(KeptIdProperty, await dal.MergedIntoAsync(personId));
}

/// <summary>Merges one record into the other (PER-6): everything linked moves to the kept record.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MergePeopleCommand : CommandBase<MergePeopleCommand>
{
    public partial Guid MergeId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(MergePeopleCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid keptId, Guid mergedId, string reason, Guid? candidateId, [Inject] IPersonMergeDal dal)
        => LoadProperty(MergeIdProperty, await dal.MergeAsync(keptId, mergedId, reason, candidateId));
}
