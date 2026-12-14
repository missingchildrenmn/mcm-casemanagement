using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>Display text for outside records.</summary>
public static class PepRecordText
{
    public static readonly IReadOnlyList<(string Value, string Display)> Kinds =
    [
        ("missing_incident", "Missing-person incident outside MCM's caseload"), ("allegation", "Allegation"), ("charge", "Charge"),
        ("conviction", "Conviction"), ("protection_order", "Protection order"), ("other", "Other"),
    ];

    /// <summary>PEP-4: accused is not convicted.</summary>
    public static readonly IReadOnlyList<(string Value, string Display)> LegalStatuses =
    [
        ("alleged", "Alleged"), ("charged", "Charged, not convicted"), ("convicted", "Convicted"), ("dismissed", "Dismissed"), ("unknown", "Unknown"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Sources =
    [
        ("public_record", "Public record"), ("law_enforcement", "Law enforcement"), ("news_report", "News report"),
        ("family_report", "Family report"), ("other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Visibilities =
    [
        (PepRecordValues.Shared, "Shared with the workers on linked cases"), (PepRecordValues.DirectorsOnly, "Directors only"),
    ];

    public static string Kind(string? value) => Find(Kinds, value);
    public static string LegalStatus(string? value) => Find(LegalStatuses, value);
    public static string Source(string? value) => Find(Sources, value);

    private static string Find(IReadOnlyList<(string Value, string Display)> list, string? value)
        => list.FirstOrDefault(x => x.Value == value).Display ?? value ?? string.Empty;
}

// Outside records on a PEP's file (PEP-3, PEP-4, PEP-14). Shared ones are read by whoever reads
// the file, Directors-only ones by the Directors; Directors record and correct them. Checked in SQL.

/// <summary>Someone involved in an outside record.</summary>
[CslaImplementProperties]
public partial class PepRecordPersonInfo : ReadOnlyBase<PepRecordPersonInfo>
{
    public partial Guid Id { get; private set; }

    /// <summary>The person record, when the user may open it.</summary>
    public partial Guid? PersonId { get; private set; }

    public partial string Name { get; private set; }
    public partial string? Role { get; private set; }

    [FetchChild]
    private void FetchChild(PepRecordPersonData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(RoleProperty, data.Role);
    }
}

public partial class PepRecordPersonList : ReadOnlyListBase<PepRecordPersonList, PepRecordPersonInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepRecordPersonData> rows, [Inject] IChildDataPortal<PepRecordPersonInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>An outside record, as the file lists it.</summary>
[CslaImplementProperties]
public partial class PepRecordInfo : ReadOnlyBase<PepRecordInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Kind { get; private set; }
    public partial DateTime? RecordDate { get; private set; }
    public partial string? Jurisdiction { get; private set; }
    public partial string? RecordNumber { get; private set; }
    public partial string Description { get; private set; }
    public partial string? LegalStatus { get; private set; }

    /// <summary>The stored values, comma-separated.</summary>
    public partial string MatchedOn { get; private set; }

    public partial string MatchConfidence { get; private set; }
    public partial string Source { get; private set; }
    public partial string Visibility { get; private set; }
    public partial int FileCount { get; private set; }
    public partial PepRecordPersonList People { get; private set; }

    [FetchChild]
    private async Task FetchChild(PepRecordData data, [Inject] IChildDataPortal<PepRecordPersonList> peoplePortal)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(RecordDateProperty, data.RecordDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(JurisdictionProperty, data.Jurisdiction);
        LoadProperty(RecordNumberProperty, data.RecordNumber);
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(LegalStatusProperty, data.LegalStatus);
        LoadProperty(MatchedOnProperty, string.Join(",", data.MatchedOn));
        LoadProperty(MatchConfidenceProperty, data.MatchConfidence);
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(VisibilityProperty, data.Visibility);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(PeopleProperty, await peoplePortal.FetchChildAsync(data.People));
    }
}

/// <summary>The outside records on a person's file that the user may see (PEP-3, PEP-14). The file's Directors add them.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepRecordList : ReadOnlyListBase<PepRecordList, PepRecordInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepRecordList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPepRecordDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepRecordInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListAsync(personId);
        if (rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "pep records"));
            await session.CommitAsync();
            throw new RecordNotFoundException("There is no file for this person that you can see.");
        }
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "pep_record",
                RecordIds: [.. rows.Select(r => r.Id), personId,
                    .. rows.SelectMany(r => r.People).Where(p => p.PersonId is not null).Select(p => p.PersonId!.Value).Distinct()],
                Detail: "pep file"));
        await session.CommitAsync();
    }

    /// <summary>Rows already read and logged by the parent (the printable file, PEP-15).</summary>
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepRecordData> rows, [Inject] IChildDataPortal<PepRecordInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Records or corrects an outside record (PEP-3, PEP-4). Directors only.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepRecordEdit : BusinessBase<PepRecordEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }

    [Display(Name = "Kind of record")]
    public partial string? Kind { get; set; }

    [Display(Name = "Date")]
    public partial DateTime? RecordDate { get; set; }

    [Display(Name = "Jurisdiction")]
    [StringLength(200)]
    public partial string? Jurisdiction { get; set; }

    [Display(Name = "Record or case number")]
    [StringLength(200)]
    public partial string? RecordNumber { get; set; }

    [Display(Name = "What it says (facts only)")]
    [StringLength(4000)]
    public partial string? Description { get; set; }

    [Display(Name = "Where it stands legally")]
    public partial string? LegalStatus { get; set; }

    [Display(Name = "Name")]
    public partial bool MatchedName { get; set; }

    [Display(Name = "Date of birth")]
    public partial bool MatchedDateOfBirth { get; set; }

    [Display(Name = "Address")]
    public partial bool MatchedAddress { get; set; }

    [Display(Name = "Photo")]
    public partial bool MatchedPhoto { get; set; }

    [Display(Name = "Something else (say what in the description)")]
    public partial bool MatchedOther { get; set; }

    [Display(Name = "How sure the match is")]
    public partial string? MatchConfidence { get; set; }

    [Display(Name = "Source")]
    public partial string? Source { get; set; }

    [Display(Name = "Who sees it")]
    public partial string? Visibility { get; set; }

    public partial PepRecordPersonList People { get; private set; }
    public partial int FileCount { get; private set; }
    public partial bool CanChange { get; private set; }
    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(KindProperty) { MessageText = "Choose the kind of record." });
        BusinessRules.AddRule(new Required(DescriptionProperty) { MessageText = "Describe the record, factually." });
        BusinessRules.AddRule(new Required(MatchConfidenceProperty) { MessageText = "Choose how sure the match is (PEP-4)." });
        BusinessRules.AddRule(new Required(SourceProperty) { MessageText = "Choose the source." });
        BusinessRules.AddRule(new Required(VisibilityProperty) { MessageText = "Choose who sees it." });
        BusinessRules.AddRule(new LegalStatusRule(LegalStatusProperty, KindProperty));
        BusinessRules.AddRule(new Dependency(KindProperty, LegalStatusProperty));
        BusinessRules.AddRule(new MatchedOnRule(MatchedNameProperty,
            [MatchedDateOfBirthProperty, MatchedAddressProperty, MatchedPhotoProperty, MatchedOtherProperty]));
        foreach (var other in new Csla.Core.IPropertyInfo[] { MatchedDateOfBirthProperty, MatchedAddressProperty, MatchedPhotoProperty, MatchedOtherProperty })
            BusinessRules.AddRule(new Dependency(other, MatchedNameProperty));
    }

    /// <summary>PEP-4: an allegation or a charge always says where it stands.</summary>
    private sealed class LegalStatusRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo kind;

        public LegalStatusRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo kind)
            : base(primary)
        {
            this.kind = kind;
            InputProperties.Add(primary);
            InputProperties.Add(kind);
        }

        protected override void Execute(IRuleContext context)
        {
            if (PepRecordValues.NeedsLegalStatus(context.InputPropertyValues[kind] as string)
                && string.IsNullOrEmpty(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Say where an allegation or a charge stands: alleged, charged, convicted, dismissed or unknown (PEP-4).");
        }
    }

    /// <summary>PEP-4: say what the record was matched on.</summary>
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
                context.AddErrorResult("Say what the record was matched on (PEP-4).");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PepRecordEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director));
        BusinessRules.AddRule(typeof(PepRecordEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PepRecordEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Create]
    private async Task Create(Guid personId, [Inject] IPepRecordDal dal, [Inject] IChildDataPortal<PepRecordPersonList> peoplePortal)
    {
        if (!await dal.CanAddAsync(personId))
            throw new RecordNotFoundException("There is no file for this person that you can add to.");
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(PersonNameProperty, string.Empty);
        LoadProperty(KindProperty, null);
        LoadProperty(RecordDateProperty, null);
        LoadProperty(JurisdictionProperty, null);
        LoadProperty(RecordNumberProperty, null);
        LoadProperty(DescriptionProperty, null);
        LoadProperty(LegalStatusProperty, null);
        LoadProperty(MatchConfidenceProperty, null);
        LoadProperty(SourceProperty, null);
        // PEP-14: outside records are shared with the file's readers by default.
        LoadProperty(VisibilityProperty, PepRecordValues.Shared);
        LoadProperty(PeopleProperty, await peoplePortal.FetchChildAsync((IReadOnlyList<PepRecordPersonData>)[]));
        LoadProperty(CanChangeProperty, true);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid recordId, [Inject] IPepRecordDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepRecordPersonList> peoplePortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(recordId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "pep_record", RecordIds: [recordId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That record doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(RecordDateProperty, data.RecordDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(JurisdictionProperty, data.Jurisdiction);
        LoadProperty(RecordNumberProperty, data.RecordNumber);
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(LegalStatusProperty, data.LegalStatus);
        LoadProperty(MatchedNameProperty, data.MatchedOn.Contains("name"));
        LoadProperty(MatchedDateOfBirthProperty, data.MatchedOn.Contains("date_of_birth"));
        LoadProperty(MatchedAddressProperty, data.MatchedOn.Contains("address"));
        LoadProperty(MatchedPhotoProperty, data.MatchedOn.Contains("photo"));
        LoadProperty(MatchedOtherProperty, data.MatchedOn.Contains("other"));
        LoadProperty(MatchConfidenceProperty, data.MatchConfidence);
        LoadProperty(SourceProperty, data.Source);
        LoadProperty(VisibilityProperty, data.Visibility);
        LoadProperty(PeopleProperty, await peoplePortal.FetchChildAsync(data.People));
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        // PEP-9: logged against the record and the person, so it shows in their access report.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "pep_record",
            RecordIds: [data.Id, data.PersonId, .. data.People.Where(p => p.PersonId is not null).Select(p => p.PersonId!.Value)]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IPepRecordDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IPepRecordDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private PepRecordUpdate ToUpdate()
    {
        var matched = new List<string>();
        if (ReadProperty(MatchedNameProperty)) matched.Add("name");
        if (ReadProperty(MatchedDateOfBirthProperty)) matched.Add("date_of_birth");
        if (ReadProperty(MatchedAddressProperty)) matched.Add("address");
        if (ReadProperty(MatchedPhotoProperty)) matched.Add("photo");
        if (ReadProperty(MatchedOtherProperty)) matched.Add("other");
        var kind = ReadProperty(KindProperty) ?? string.Empty;
        return new PepRecordUpdate(
            ReadProperty(IdProperty), ReadProperty(PersonIdProperty), kind,
            ReadProperty(RecordDateProperty) is { } d ? DateOnly.FromDateTime(d) : null,
            ReadProperty(JurisdictionProperty), ReadProperty(RecordNumberProperty),
            ReadProperty(DescriptionProperty) ?? string.Empty,
            !PepRecordValues.NeedsLegalStatus(kind) || string.IsNullOrEmpty(ReadProperty(LegalStatusProperty)) ? null : ReadProperty(LegalStatusProperty),
            matched, ReadProperty(MatchConfidenceProperty) ?? string.Empty, ReadProperty(SourceProperty) ?? string.Empty,
            ReadProperty(VisibilityProperty) ?? PepRecordValues.Shared, ReadProperty(VersionProperty));
    }
}

/// <summary>Adds or removes someone involved in an outside record (PEP-3). Directors only.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepRecordPersonCommand : CommandBase<PepRecordPersonCommand>
{
    public partial Guid? InvolvedId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepRecordPersonCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Adds a person record or a name.</summary>
    [Execute]
    private async Task Execute(Guid recordId, Guid? personId, string? name, string? role, [Inject] IPepRecordDal dal)
        => LoadProperty(InvolvedIdProperty, await dal.AddPersonAsync(recordId, personId, name, role));

    /// <summary>Removes someone added by mistake.</summary>
    [Execute]
    private async Task Execute(Guid recordId, Guid involvedId, [Inject] IPepRecordDal dal)
    {
        await dal.RemovePersonAsync(recordId, involvedId);
        LoadProperty(InvolvedIdProperty, null);
    }
}
