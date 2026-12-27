using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Publicity about a case (CASE-19, CASE-29) and its take-down (CASE-30). Checked again in SQL.

/// <summary>A publicity record as the case page lists it.</summary>
[CslaImplementProperties]
public partial class PublicityInfo : ReadOnlyBase<PublicityInfo>
{
    public partial Guid Id { get; private set; }
    public partial string TypeName { get; private set; }

    /// <summary>The service needing consent its type belongs to, if any (CASE-27).</summary>
    public partial string? Service { get; private set; }

    public partial string? WhereRan { get; private set; }
    public partial DateTime StartedOn { get; private set; }
    public partial DateTime? EndedOn { get; private set; }
    public partial string? ApprovedBy { get; private set; }
    public partial DateTime? ApprovedAt { get; private set; }
    public partial int FileCount { get; private set; }

    /// <summary>A take-down task still open for it (CASE-30).</summary>
    public partial Guid? OpenTakeDownTaskId { get; private set; }

    public bool IsRunning => EndedOn is null;

    [FetchChild]
    private void FetchChild(PublicitySummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(ServiceProperty, data.Service);
        LoadProperty(WhereRanProperty, data.WhereRan);
        LoadProperty(StartedOnProperty, data.StartedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(EndedOnProperty, data.EndedOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ApprovedByProperty, data.ApprovedBy);
        LoadProperty(ApprovedAtProperty, data.ApprovedAt);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(OpenTakeDownTaskIdProperty, data.OpenTakeDownTaskId);
    }
}

public partial class PublicityList : ReadOnlyListBase<PublicityList, PublicityInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PublicitySummaryData> rows, [Inject] IChildDataPortal<PublicityInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A kind of publicity to choose from.</summary>
[CslaImplementProperties]
public partial class PublicityTypeInfo : ReadOnlyBase<PublicityTypeInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Service { get; private set; }
    public partial bool IsPublicInformation { get; private set; }
    public partial bool Retired { get; private set; }

    [FetchChild]
    private void FetchChild(PublicityTypeChoice data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(ServiceProperty, data.Service);
        LoadProperty(IsPublicInformationProperty, data.IsPublicInformation);
        LoadProperty(RetiredProperty, data.Retired);
    }
}

public partial class PublicityTypeList : ReadOnlyListBase<PublicityTypeList, PublicityTypeInfo>
{
    public PublicityTypeInfo? Find(string? id) => Guid.TryParse(id, out var g) ? this.FirstOrDefault(t => t.Id == g) : null;

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PublicityTypeChoice> rows, [Inject] IChildDataPortal<PublicityTypeInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Records or changes publicity about a case (CASE-19, CASE-29).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PublicityEdit : BusinessBase<PublicityEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid CaseId { get; private set; }
    public partial string CaseNumber { get; private set; }

    /// <summary>The type, as a Guid string (for the drop-down).</summary>
    [Display(Name = "Kind")]
    public partial string? TypeId { get; set; }

    [Display(Name = "Where it ran")]
    [StringLength(500)]
    public partial string? WhereRan { get; set; }

    [Display(Name = "Started")]
    public partial DateTime? StartedOn { get; set; }

    [Display(Name = "Ended (taken down)")]
    public partial DateTime? EndedOn { get; set; }

    [Display(Name = "Source (link, or where the copy came from)")]
    [StringLength(2000)]
    public partial string? Source { get; set; }

    [Display(Name = "Notes")]
    [StringLength(4000)]
    public partial string? Notes { get; set; }

    public partial PublicityTypeList Types { get; private set; }

    /// <summary>Limits on media use from the case's consent forms (PER-9), if any.</summary>
    public partial string? MediaRestrictions { get; private set; }
    public partial string? ApprovedBy { get; private set; }
    public partial DateTime? ApprovedAt { get; private set; }
    public partial string? RecordedBy { get; private set; }
    public partial DateTime? RecordedAt { get; private set; }
    public partial int FileCount { get; private set; }
    public partial bool CanChange { get; private set; }
    public partial bool CanApprove { get; private set; }
    public partial long Version { get; private set; }

    public PublicityTypeInfo? Type => Types.Find(TypeId);

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(TypeIdProperty) { MessageText = "Choose the kind of publicity." });
        BusinessRules.AddRule(new Required(StartedOnProperty) { MessageText = "Give the date it started." });
        BusinessRules.AddRule(new DateNotBefore(EndedOnProperty, StartedOnProperty, "The end date can't be before the start date."));
        BusinessRules.AddRule(new Dependency(StartedOnProperty, EndedOnProperty));
        BusinessRules.AddRule(new SourceRule(SourceProperty, TypeIdProperty));
        BusinessRules.AddRule(new Dependency(TypeIdProperty, SourceProperty));
    }

    /// <summary>Shared public information keeps its source (CASE-29).</summary>
    private sealed class SourceRule : BusinessRule
    {
        public SourceRule(Csla.Core.IPropertyInfo source, Csla.Core.IPropertyInfo type)
            : base(source)
        {
            InputProperties.Add(source);
            InputProperties.Add(type);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.Target is PublicityEdit { Type.IsPublicInformation: true }
                && string.IsNullOrWhiteSpace(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Give the source: a link, or where the copy came from (CASE-29).");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PublicityEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(PublicityEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(PublicityEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    /// <summary>The restrictions are client data: showing them is in the case's and each person's access report.</summary>
    private async Task LoadRestrictionsAsync(PublicityChoicesData choices, Guid caseId, IAuditDal audit)
    {
        LoadProperty(MediaRestrictionsProperty, choices.MediaRestrictions.Count == 0 ? null
            : string.Join('\n', choices.MediaRestrictions.Select(r => r.Text)));
        Guid[] people = [.. choices.MediaRestrictions.Select(r => r.PersonId).Distinct()];
        if (people.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: people, CaseId: caseId,
                Detail: "media restrictions"));
    }

    [Create]
    private async Task Create(Guid caseId, [Inject] IPublicityDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PublicityTypeList> typesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var choices = await dal.GetChoicesAsync(caseId);
        if (choices is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That case doesn't exist, or you can't change it.");
        }
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(CaseNumberProperty, choices.CaseNumber);
        LoadProperty(TypesProperty, await typesPortal.FetchChildAsync(choices.Types));
        await LoadRestrictionsAsync(choices, caseId, audit);
        LoadProperty(TypeIdProperty, null);
        LoadProperty(WhereRanProperty, null);
        LoadProperty(StartedOnProperty, null);
        LoadProperty(EndedOnProperty, null);
        LoadProperty(SourceProperty, null);
        LoadProperty(NotesProperty, null);
        LoadProperty(CanChangeProperty, true);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
            Detail: "new publicity"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid publicityId, [Inject] IPublicityDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PublicityTypeList> typesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(publicityId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "publicity", RecordIds: [publicityId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That publicity record doesn't exist, or you can't see the case.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(CaseNumberProperty, data.CaseNumber);
        LoadProperty(TypesProperty, await typesPortal.FetchChildAsync(data.Choices.Types));
        await LoadRestrictionsAsync(data.Choices, data.CaseId, audit);
        LoadProperty(TypeIdProperty, data.TypeId.ToString());
        LoadProperty(WhereRanProperty, data.WhereRan);
        LoadProperty(StartedOnProperty, data.StartedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(EndedOnProperty, data.EndedOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(ApprovedByProperty, data.ApprovedBy);
        LoadProperty(ApprovedAtProperty, data.ApprovedAt);
        LoadProperty(RecordedByProperty, data.RecordedBy);
        LoadProperty(RecordedAtProperty, data.RecordedAt);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(CanApproveProperty, data.CanApprove);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "publicity", RecordIds: [data.Id], CaseId: data.CaseId));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IPublicityDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IPublicityDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private PublicityUpdate ToUpdate() => new(
        ReadProperty(IdProperty), ReadProperty(CaseIdProperty),
        Guid.TryParse(ReadProperty(TypeIdProperty), out var type) ? type : Guid.Empty,
        ReadProperty(WhereRanProperty),
        DateOnly.FromDateTime(ReadProperty(StartedOnProperty) ?? DateTime.MinValue),
        ReadProperty(EndedOnProperty) is { } end ? DateOnly.FromDateTime(end) : null,
        ReadProperty(SourceProperty), ReadProperty(NotesProperty), ReadProperty(VersionProperty));
}

/// <summary>A Director approves publicity (CASE-19), with consent on file when its type needs it (CASE-28).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ApprovePublicityCommand : CommandBase<ApprovePublicityCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ApprovePublicityCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    [Execute]
    private async Task Execute(Guid caseId, Guid publicityId, [Inject] IPublicityDal dal)
    {
        await dal.ApproveAsync(caseId, publicityId);
        LoadProperty(DoneProperty, true);
    }
}
