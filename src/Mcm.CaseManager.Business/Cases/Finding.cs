using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Background findings on a case participant (BGC-1 to BGC-6). Seen with the case and changed by
// whoever may change it; both checked again in SQL.

/// <summary>How findings' coded values are shown.</summary>
public static class FindingText
{
    public static readonly IReadOnlyList<(string Value, string Display)> RecordTypes =
    [
        ("criminal_case", "Criminal case"), ("arrest", "Arrest"), ("warrant", "Warrant"),
        ("protection_order", "Protection order"), ("registry_entry", "Registry entry"), ("other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Confidence =
    [
        ("confirmed", "Confirmed: it is this person"), ("likely", "Likely this person"), ("possible", "Possible match only"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> MatchedOn =
    [
        ("name", "Name"), ("date_of_birth", "Date of birth"), ("address", "Address"), ("photo", "Photo"), ("other", "Other"),
    ];

    public static string RecordType(string? value) => Find(RecordTypes, value);
    public static string MatchedOnText(IEnumerable<string> values) => string.Join(", ", values.Select(v => Find(MatchedOn, v).ToLowerInvariant()));

    public static string ConfidenceShort(string? value) => value switch
    {
        "confirmed" => "Confirmed",
        "likely" => "Possible match: likely",
        "possible" => "Possible match",
        _ => value ?? string.Empty,
    };

    private static string Find(IReadOnlyList<(string Value, string Display)> list, string? value)
        => list.FirstOrDefault(x => x.Value == value).Display ?? value ?? string.Empty;
}

/// <summary>A finding as the participant's list shows it.</summary>
[CslaImplementProperties]
public partial class FindingInfo : ReadOnlyBase<FindingInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Source { get; private set; }
    public partial string RecordType { get; private set; }
    public partial string? Jurisdiction { get; private set; }
    public partial string? RecordNumber { get; private set; }
    public partial DateTime? RecordDate { get; private set; }
    public partial string? Description { get; private set; }
    public partial string? Disposition { get; private set; }
    public partial string MatchedOn { get; private set; }
    public partial string MatchConfidence { get; private set; }
    public partial DateTime CheckedOn { get; private set; }
    public partial string? CheckedByName { get; private set; }
    public partial int FileCount { get; private set; }

    /// <summary>Not confirmed as this person: shown as a possible match, never as fact (BGC-2).</summary>
    public bool IsUnconfirmed => MatchConfidence != "confirmed";

    [FetchChild]
    private void FetchChild(FindingSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(RecordTypeProperty, data.RecordType);
        LoadProperty(JurisdictionProperty, data.Jurisdiction);
        LoadProperty(RecordNumberProperty, data.RecordNumber);
        LoadProperty(RecordDateProperty, data.RecordDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(DispositionProperty, data.Disposition);
        LoadProperty(MatchedOnProperty, FindingText.MatchedOnText(data.MatchedOn));
        LoadProperty(MatchConfidenceProperty, data.MatchConfidence);
        LoadProperty(CheckedOnProperty, data.CheckedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(CheckedByNameProperty, data.CheckedByName);
        LoadProperty(FileCountProperty, data.FileCount);
    }
}

public partial class FindingList : ReadOnlyListBase<FindingList, FindingInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<FindingSummaryData> rows, [Inject] IChildDataPortal<FindingInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One person's findings on a case (BGC-1), for the participant page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ParticipantFindings : ReadOnlyBase<ParticipantFindings>
{
    public partial Guid CaseId { get; private set; }
    public partial Guid ParticipantId { get; private set; }
    public partial bool CanEdit { get; private set; }
    public partial FindingList Findings { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ParticipantFindings), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid caseId, Guid participantId, [Inject] IFindingDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<FindingList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListAsync(caseId, participantId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That person isn't on this case, or you can't see the case.");
        }
        LoadProperty(CaseIdProperty, caseId);
        LoadProperty(ParticipantIdProperty, participantId);
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(FindingsProperty, await listPortal.FetchChildAsync(data.Findings));
        if (data.Findings.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "finding",
                RecordIds: [.. data.Findings.Select(f => f.Id)], CaseId: caseId));
        await session.CommitAsync();
    }
}

/// <summary>Records or corrects a background finding (BGC-1, BGC-2).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class FindingEdit : BusinessBase<FindingEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid CaseId { get; private set; }
    public partial string CaseNumber { get; private set; }
    public partial Guid ParticipantId { get; private set; }
    public partial string ParticipantName { get; private set; }

    [Display(Name = "Source")]
    [StringLength(200)]
    public partial string? Source { get; set; }

    [Display(Name = "Kind of record")]
    public partial string? RecordType { get; set; }

    [Display(Name = "Jurisdiction")]
    [StringLength(200)]
    public partial string? Jurisdiction { get; set; }

    [Display(Name = "Case or record number")]
    [StringLength(200)]
    public partial string? RecordNumber { get; set; }

    [Display(Name = "Date of the record")]
    public partial DateTime? RecordDate { get; set; }

    [Display(Name = "What it says")]
    [StringLength(4000)]
    public partial string? Description { get; set; }

    [Display(Name = "Outcome (disposition)")]
    [StringLength(1000)]
    public partial string? Disposition { get; set; }

    [Display(Name = "Name")]
    public partial bool MatchedName { get; set; }

    [Display(Name = "Date of birth")]
    public partial bool MatchedDateOfBirth { get; set; }

    [Display(Name = "Address")]
    public partial bool MatchedAddress { get; set; }

    [Display(Name = "Photo")]
    public partial bool MatchedPhoto { get; set; }

    [Display(Name = "Something else (say what in the notes)")]
    public partial bool MatchedOther { get; set; }

    [Display(Name = "How sure the match is")]
    public partial string? MatchConfidence { get; set; }

    [Display(Name = "Checked on")]
    public partial DateTime? CheckedOn { get; set; }

    [Display(Name = "Notes")]
    [StringLength(4000)]
    public partial string? Notes { get; set; }

    /// <summary>Who checked (BGC-1), as a Guid string for the drop-down; whoever records it by default.</summary>
    [Display(Name = "Checked by")]
    public partial string? CheckedBy { get; set; }

    public partial ConnectionChoiceList Checkers { get; private set; }
    public partial int FileCount { get; private set; }
    public partial bool CanChange { get; private set; }
    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(SourceProperty) { MessageText = "Give the source, for example state court records." });
        BusinessRules.AddRule(new Required(RecordTypeProperty) { MessageText = "Choose the kind of record." });
        BusinessRules.AddRule(new Required(MatchConfidenceProperty) { MessageText = "Choose how sure the match is (BGC-2)." });
        BusinessRules.AddRule(new Required(CheckedOnProperty) { MessageText = "Give the date it was checked." });
        BusinessRules.AddRule(new Required(CheckedByProperty) { MessageText = "Choose who checked." });
        BusinessRules.AddRule(new NotInFuture(CheckedOnProperty));
        BusinessRules.AddRule(new NotInFuture(RecordDateProperty));
        BusinessRules.AddRule(new MatchedOnRule(MatchedNameProperty,
            [MatchedDateOfBirthProperty, MatchedAddressProperty, MatchedPhotoProperty, MatchedOtherProperty]));
        foreach (var other in new Csla.Core.IPropertyInfo[] { MatchedDateOfBirthProperty, MatchedAddressProperty, MatchedPhotoProperty, MatchedOtherProperty })
            BusinessRules.AddRule(new Dependency(other, MatchedNameProperty));
    }

    /// <summary>BGC-2: say what the record was matched on.</summary>
    private sealed class MatchedOnRule : BusinessRule
    {
        public MatchedOnRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo[] others)
            : base(primary)
        {
            InputProperties.Add(primary);
            foreach (var other in others)
                InputProperties.Add(other);
        }

        protected override void Execute(IRuleContext context)
        {
            if (!context.InputPropertyValues.Values.OfType<bool>().Any(v => v))
                context.AddErrorResult("Say what the record was matched on (BGC-2).");
        }
    }

    private sealed class NotInFuture : BusinessRule
    {
        public NotInFuture(Csla.Core.IPropertyInfo primary)
            : base(primary) => InputProperties.Add(primary);

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime d
                && DateOnly.FromDateTime(d) > McmTime.LocalDate(DateTimeOffset.UtcNow))
                context.AddErrorResult("A date can't be in the future.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(FindingEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        // BGC-3: seen by whoever sees the case (checked in SQL), Intake included.
        BusinessRules.AddRule(typeof(FindingEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(FindingEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Create]
    private async Task Create(Guid caseId, Guid participantId, [Inject] IFindingDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IUserContext user, [Inject] IChildDataPortal<ConnectionChoiceList> choicesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var parent = await dal.GetParentAsync(caseId, participantId);
        if (parent is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "case", RecordIds: [caseId], CaseId: caseId));
            await session.CommitAsync();
            throw new RecordNotFoundException("That person isn't on this case, or you can't change the case.");
        }
        LoadParent(parent);
        LoadProperty(SourceProperty, null);
        LoadProperty(RecordTypeProperty, null);
        LoadProperty(JurisdictionProperty, null);
        LoadProperty(RecordNumberProperty, null);
        LoadProperty(RecordDateProperty, null);
        LoadProperty(DescriptionProperty, null);
        LoadProperty(DispositionProperty, null);
        LoadProperty(MatchConfidenceProperty, null);
        LoadProperty(CheckedOnProperty, McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue));
        LoadProperty(NotesProperty, null);
        LoadProperty(CheckersProperty, await choicesPortal.FetchChildAsync(await dal.ListCheckersAsync(null)));
        LoadProperty(CheckedByProperty, Checkers.Any(c => c.Id == user.UserId) ? user.UserId.ToString() : null);
        LoadProperty(CanChangeProperty, true);
        // The page shows who the finding will be about.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId, Detail: "new background finding"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid findingId, [Inject] IFindingDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConnectionChoiceList> choicesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(findingId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "finding", RecordIds: [findingId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That finding doesn't exist, or you can't see the case.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadParent(data.Parent);
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(RecordTypeProperty, data.RecordType);
        LoadProperty(JurisdictionProperty, data.Jurisdiction);
        LoadProperty(RecordNumberProperty, data.RecordNumber);
        LoadProperty(RecordDateProperty, data.RecordDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(DispositionProperty, data.Disposition);
        LoadProperty(MatchedNameProperty, data.MatchedOn.Contains("name"));
        LoadProperty(MatchedDateOfBirthProperty, data.MatchedOn.Contains("date_of_birth"));
        LoadProperty(MatchedAddressProperty, data.MatchedOn.Contains("address"));
        LoadProperty(MatchedPhotoProperty, data.MatchedOn.Contains("photo"));
        LoadProperty(MatchedOtherProperty, data.MatchedOn.Contains("other"));
        LoadProperty(MatchConfidenceProperty, data.MatchConfidence);
        LoadProperty(CheckedOnProperty, data.CheckedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(CheckersProperty, await choicesPortal.FetchChildAsync(await dal.ListCheckersAsync(data.CheckedById)));
        LoadProperty(CheckedByProperty, data.CheckedById?.ToString());
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "finding", RecordIds: [data.Id], CaseId: data.Parent.CaseId));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    private void LoadParent(FindingParentData parent)
    {
        LoadProperty(CaseIdProperty, parent.CaseId);
        LoadProperty(CaseNumberProperty, parent.CaseNumber);
        LoadProperty(ParticipantIdProperty, parent.ParticipantId);
        LoadProperty(ParticipantNameProperty, parent.ParticipantName);
    }

    [Insert]
    private async Task Insert([Inject] IFindingDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IFindingDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private FindingUpdate ToUpdate()
    {
        var matched = new List<string>();
        if (ReadProperty(MatchedNameProperty)) matched.Add("name");
        if (ReadProperty(MatchedDateOfBirthProperty)) matched.Add("date_of_birth");
        if (ReadProperty(MatchedAddressProperty)) matched.Add("address");
        if (ReadProperty(MatchedPhotoProperty)) matched.Add("photo");
        if (ReadProperty(MatchedOtherProperty)) matched.Add("other");
        return new FindingUpdate(
            ReadProperty(IdProperty), ReadProperty(CaseIdProperty), ReadProperty(ParticipantIdProperty),
            ReadProperty(SourceProperty) ?? string.Empty, ReadProperty(RecordTypeProperty) ?? string.Empty,
            ReadProperty(JurisdictionProperty), ReadProperty(RecordNumberProperty),
            ReadProperty(RecordDateProperty) is { } rd ? DateOnly.FromDateTime(rd) : null,
            ReadProperty(DescriptionProperty), ReadProperty(DispositionProperty), matched,
            ReadProperty(MatchConfidenceProperty) ?? string.Empty,
            Guid.TryParse(ReadProperty(CheckedByProperty), out var checker) ? checker : null,
            DateOnly.FromDateTime(ReadProperty(CheckedOnProperty) ?? DateTime.MinValue),
            ReadProperty(NotesProperty), ReadProperty(VersionProperty));
    }
}
