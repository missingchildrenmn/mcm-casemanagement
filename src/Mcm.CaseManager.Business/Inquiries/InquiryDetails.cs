using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// The help request tab (INQ-4, INQ-5). Every inquiry has one, filled in or not; it is saved
/// once something is entered, and kept when the inquiry's type changes (INQ-2).
/// </summary>
[CslaImplementProperties]
public partial class HelpRequestEdit : BusinessBase<HelpRequestEdit>
{
    [Display(Name = "Missing person (subject)")]
    public partial Guid? SubjectPersonId { get; private set; }

    public partial string? SubjectPersonName { get; private set; }

    [Display(Name = "Last confirmed contact with the subject")]
    [StringLength(1000)]
    public partial string? LastContact { get; set; }

    [Display(Name = "Source of the last contact")]
    public partial string? LastContactSource { get; set; }

    [Display(Name = "Evidence status")]
    [StringLength(1000)]
    public partial string? EvidenceStatus { get; set; }

    [Display(Name = "Triage priority")]
    public partial string? Priority { get; set; }

    [Display(Name = "Assigned to")]
    public partial Guid? AssignedUserId { get; set; }

    [Display(Name = "Disposition")]
    public partial string? Disposition { get; set; }

    /// <summary>True when nothing has been entered on the tab.</summary>
    public bool IsEmpty => SubjectPersonId is null && string.IsNullOrWhiteSpace(LastContact)
        && string.IsNullOrEmpty(LastContactSource) && string.IsNullOrWhiteSpace(EvidenceStatus)
        && string.IsNullOrEmpty(Priority) && AssignedUserId is null && string.IsNullOrEmpty(Disposition);

    /// <summary>Links the subject to a person record, or clears the link.</summary>
    public void SetSubject(Guid? personId, string? name)
    {
        SubjectPersonId = personId;
        LoadProperty(SubjectPersonNameProperty, personId is null ? null : name);
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new OneOfRule(LastContactSourceProperty, InquiryValues.Sources, allowEmpty: true, "Choose where this came from."));
        BusinessRules.AddRule(new OneOfRule(PriorityProperty, InquiryValues.Priorities, allowEmpty: true, "Choose a priority from the list."));
        BusinessRules.AddRule(new OneOfRule(DispositionProperty, InquiryValues.Dispositions, allowEmpty: true, "Choose a disposition from the list."));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        await BusinessRules.CheckRulesAsync();
    }

    /// <summary>No row yet: the tab hasn't been filled in.</summary>
    public static readonly HelpRequestData None = new(null, null, null, null, null, null, null, null);

    /// <summary>Whether the tab has a stored row; an empty tab without one is never written.</summary>
    public partial bool IsStored { get; private set; }

    [FetchChild]
    private async Task FetchChild(HelpRequestData data)
    {
        LoadProperty(IsStoredProperty, !ReferenceEquals(data, None));
        LoadProperty(SubjectPersonIdProperty, data.SubjectPersonId);
        LoadProperty(SubjectPersonNameProperty, data.SubjectPersonName);
        LoadProperty(LastContactProperty, data.LastContact);
        LoadProperty(LastContactSourceProperty, data.LastContactSource);
        LoadProperty(EvidenceStatusProperty, data.EvidenceStatus);
        LoadProperty(PriorityProperty, data.Priority);
        LoadProperty(AssignedUserIdProperty, data.AssignedUserId);
        LoadProperty(DispositionProperty, data.Disposition);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid inquiryId, [Inject] IInquiryDal dal)
    {
        // An untouched tab isn't stored; once it's saved with data, later saves update it.
        await UpdateChild(inquiryId, dal);
    }

    [UpdateChild]
    private async Task UpdateChild(Guid inquiryId, [Inject] IInquiryDal dal)
    {
        if (IsEmpty && !IsStored)
            return;
        await dal.UpsertHelpRequestAsync(inquiryId, ToData());
        LoadProperty(IsStoredProperty, true);
    }

    private HelpRequestData ToData() => new(
        ReadProperty(SubjectPersonIdProperty), null, Clean(ReadProperty(LastContactProperty)),
        Blank(ReadProperty(LastContactSourceProperty)), Clean(ReadProperty(EvidenceStatusProperty)),
        Blank(ReadProperty(PriorityProperty)), ReadProperty(AssignedUserIdProperty), Blank(ReadProperty(DispositionProperty)));

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string? Blank(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

/// <summary>
/// The tip tab (TIP-1): when and where the caller got the information, confidentiality,
/// verification and who follows it up. Filled in later by whoever works the tip.
/// </summary>
[CslaImplementProperties]
public partial class TipEdit : BusinessBase<TipEdit>
{
    [Display(Name = "When the caller got the information")]
    public partial DateTimeOffset? InformationAt { get; set; }

    [Display(Name = "That time is approximate")]
    public partial bool InformationApproximate { get; set; }

    [Display(Name = "When, in the caller's words")]
    [StringLength(500)]
    public partial string? InformationWhenText { get; set; }

    [Display(Name = "Where the caller got it")]
    [StringLength(1000)]
    public partial string? InformationWhere { get; set; }

    [Display(Name = "Protect the source")]
    public partial bool SourceProtected { get; set; }

    [Display(Name = "Verification")]
    public partial string Verification { get; set; }

    [Display(Name = "Follow-up owner")]
    public partial Guid? FollowUpUserId { get; set; }

    public bool IsEmpty => InformationAt is null && !InformationApproximate
        && string.IsNullOrWhiteSpace(InformationWhenText) && string.IsNullOrWhiteSpace(InformationWhere)
        && !SourceProtected && Verification == "unverified" && FollowUpUserId is null;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new OneOfRule(VerificationProperty, InquiryValues.Verification, allowEmpty: false, "Choose a verification status."));
        BusinessRules.AddRule(new NotInFutureRule(InformationAtProperty, "That time can't be in the future."));
        BusinessRules.AddRule(new MayChangeProtection(SourceProtectedProperty));
    }

    /// <summary>
    /// TIP-2: only one who may see the source changes its protection (the data layer keeps the
    /// stored value for anyone else).
    /// </summary>
    private sealed class MayChangeProtection : AuthorizationRule
    {
        public MayChangeProtection(Csla.Core.IPropertyInfo sourceProtected)
            : base(AuthorizationActions.WriteProperty, sourceProtected)
            => CacheResult = false;

        protected override void Execute(IAuthorizationContext context)
            => context.HasPermission = context.Target is TipEdit { Parent: not InquiryEdit { SourceHidden: true } };
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(VerificationProperty, "unverified");
        await BusinessRules.CheckRulesAsync();
    }

    /// <summary>No row yet: the tab hasn't been filled in.</summary>
    public static readonly TipData None = new(null, false, null, null, false, "unverified", null);

    /// <summary>Whether the tab has a stored row; an empty tab without one is never written.</summary>
    public partial bool IsStored { get; private set; }

    [FetchChild]
    private async Task FetchChild(TipData data)
    {
        LoadProperty(IsStoredProperty, !ReferenceEquals(data, None));
        LoadProperty(InformationAtProperty, data.InformationAt);
        LoadProperty(InformationApproximateProperty, data.InformationApproximate);
        LoadProperty(InformationWhenTextProperty, data.InformationWhenText);
        LoadProperty(InformationWhereProperty, data.InformationWhere);
        LoadProperty(SourceProtectedProperty, data.SourceProtected);
        LoadProperty(VerificationProperty, data.Verification);
        LoadProperty(FollowUpUserIdProperty, data.FollowUpUserId);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid inquiryId, [Inject] IInquiryDal dal)
    {
        await UpdateChild(inquiryId, dal);
    }

    [UpdateChild]
    private async Task UpdateChild(Guid inquiryId, [Inject] IInquiryDal dal)
    {
        if (IsEmpty && !IsStored)
            return;
        await dal.UpsertTipAsync(inquiryId, ToData());
        LoadProperty(IsStoredProperty, true);
    }

    private TipData ToData() => new(
        ReadProperty(InformationAtProperty), ReadProperty(InformationApproximateProperty),
        HelpRequestEdit.Clean(ReadProperty(InformationWhenTextProperty)), HelpRequestEdit.Clean(ReadProperty(InformationWhereProperty)),
        ReadProperty(SourceProtectedProperty), ReadProperty(VerificationProperty), ReadProperty(FollowUpUserIdProperty));
}

/// <summary>Another inquiry from the same call (INQ-9).</summary>
[CslaImplementProperties]
public partial class LinkedInquiryInfo : ReadOnlyBase<LinkedInquiryInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Number { get; private set; }
    public partial string TypeName { get; private set; }

    [FetchChild]
    private void FetchChild(LinkedInquiryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(TypeNameProperty, data.TypeName);
    }
}

public partial class LinkedInquiryList : ReadOnlyListBase<LinkedInquiryList, LinkedInquiryInfo>
{
    [CreateChild]
    private void CreateChild() => IsReadOnly = true;

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<LinkedInquiryData> rows, [Inject] IChildDataPortal<LinkedInquiryInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
