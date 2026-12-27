using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// One incoming contact (INQ-1 to INQ-5, INQ-8, INQ-9, TIP-1): the main tab, plus a help
/// request tab and a tip tab that are kept whatever the type is, so changing the type loses
/// nothing (INQ-2). Only the date and time received is required.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class InquiryEdit : BusinessBase<InquiryEdit>
{
    public partial Guid Id { get; private set; }

    /// <summary>I-YY-MMDD-NN, given when first saved; empty until then.</summary>
    public partial string Number { get; private set; }

    [Display(Name = "Received")]
    public partial DateTimeOffset ReceivedAt { get; set; }

    /// <summary>
    /// HIST-1: entered from a paper record, with its original date received; chosen when the
    /// inquiry is first saved and kept from then on (the database refuses a change). Saved as
    /// closed, it closed on the day received.
    /// </summary>
    [Display(Name = "Entered from a paper record (back-entry)")]
    public partial bool BackEntered { get; set; }

    [Display(Name = "How they contacted us")]
    public partial string? Channel { get; set; }

    [Display(Name = "Type")]
    public partial Guid TypeId { get; private set; }

    /// <summary>The type's fixed code (help_request, tip, ...), which says which tab is its own.</summary>
    public partial string? TypeCode { get; private set; }

    public partial string TypeName { get; private set; }

    /// <summary>What the inquiry was first recorded as (INQ-2).</summary>
    public partial string FirstTypeName { get; private set; }

    public partial DateTimeOffset RecordedAt { get; private set; }

    public partial string? RecordedByName { get; private set; }

    [Display(Name = "Caller's name, as given")]
    [StringLength(200)]
    public partial string? CallerName { get; set; }

    [Display(Name = "Caller's phone, as given")]
    [StringLength(100)]
    public partial string? CallerPhone { get; set; }

    public partial Guid? CallerPersonId { get; private set; }

    public partial string? CallerPersonName { get; private set; }

    /// <summary>
    /// TIP-2: a source-protected tip whose caller this user may not see. The data layer returns
    /// no caller and keeps the stored one on save; the caller properties can't be read or changed.
    /// </summary>
    public partial bool SourceHidden { get; private set; }

    /// <summary>TIP-6: a new tip recorded from a case is attached to it as it is saved, in the same transaction.</summary>
    public partial Guid? AttachToCaseId { get; private set; }

    /// <summary>Records this new tip from a case: saved as a tip, it is attached to the case.</summary>
    public void RecordForCase(Guid caseId)
    {
        if (!IsNew)
            throw new InvalidOperationException("Only a new inquiry is recorded from a case.");
        LoadProperty(AttachToCaseIdProperty, caseId);
        BusinessRules.CheckRules(TypeIdProperty);
    }

    [Display(Name = "Who it is about")]
    [StringLength(200)]
    public partial string? AboutName { get; set; }

    [Display(Name = "Their age or date of birth, if known")]
    [StringLength(100)]
    public partial string? AboutAge { get; set; }

    [Display(Name = "Police agency")]
    [StringLength(200)]
    public partial string? PoliceAgency { get; set; }

    [Display(Name = "Police case number")]
    [StringLength(100)]
    public partial string? PoliceCaseNumber { get; set; }

    [Display(Name = "What they told us")]
    [StringLength(20000)]
    public partial string? Description { get; set; }

    [Display(Name = "Source of this account")]
    public partial string? DescriptionSource { get; set; }

    public partial string Status { get; private set; }

    /// <summary>Why the status is being changed, saved with the change (INQ-8).</summary>
    public partial string? StatusChangeReason { get; private set; }

    /// <summary>The inquiry this one was split from, when one call was two inquiries (INQ-9).</summary>
    public partial Guid? RelatedInquiryId { get; private set; }

    public partial long Version { get; private set; }

    public partial HelpRequestEdit HelpRequest { get; private set; }

    public partial TipEdit Tip { get; private set; }

    /// <summary>MCM's intake form (INQ-13), filled in on this call or a later one.</summary>
    public partial IntakeFormEdit IntakeForm { get; private set; }

    /// <summary>The form was started on this page, so saving doesn't start it again.</summary>
    public partial bool FormStarted { get; private set; }

    public partial LinkedInquiryList Linked { get; private set; }

    public bool IsClosed => Status == InquiryValues.StatusClosed;

    /// <summary>Changes the type; nothing entered on any tab is lost (INQ-2).</summary>
    public void SetType(LookupInfo type)
    {
        ArgumentNullException.ThrowIfNull(type);
        LoadProperty(TypeCodeProperty, type.Code);
        LoadProperty(TypeNameProperty, type.Name);
        // Last: it runs the type's rules, which read the code, and then tells the page, which works
        // out whether the inquiry can be saved.
        TypeId = type.Id;
    }

    /// <summary>
    /// INQ-13: makes the inquiry an intake and starts its form from what the call already gave.
    /// </summary>
    public void StartIntake(LookupInfo intakeType)
    {
        ArgumentNullException.ThrowIfNull(intakeType);
        if (intakeType.Code != InquiryValues.TypeIntake)
            throw new ArgumentException("Choose the intake type.", nameof(intakeType));
        SetType(intakeType);
        CopyCallToForm();
    }

    /// <summary>Whether the caller may be copied to the form, which everyone who sees the inquiry sees (TIP-2).</summary>
    public bool CallerCanGoOnForm => !SourceHidden && !Tip.SourceProtected;

    /// <summary>
    /// Fills the form's empty names from the inquiry: who it is about, and the caller as the
    /// person requesting assistance. Whatever is already on the form stays.
    /// </summary>
    public void CopyCallToForm()
    {
        // From here on the page shows what was copied: a save mustn't put back what the user takes off again.
        LoadProperty(FormStartedProperty, true);
        CopyToForm();
    }

    /// <summary>The caller's phone belongs on the form only when the caller is who asks for assistance.</summary>
    public bool CallerIsRequester => CallerCanGoOnForm && !string.IsNullOrWhiteSpace(CallerName)
        && SplitRequester(CallerName) == (IntakeForm.RequesterGivenName ?? string.Empty, IntakeForm.RequesterFamilyName ?? string.Empty);

    private static (string Given, string Family) SplitRequester(string name)
    {
        var (given, middle, family) = SplitName(name);
        return (middle is null ? given ?? string.Empty : Limit($"{given} {middle}", 100), family ?? string.Empty);
    }

    private void CopyToForm()
    {
        var form = IntakeForm;
        if (form.IsLocked)
            return;
        if (form.FullName.Length == 0 && !string.IsNullOrWhiteSpace(AboutName))
            (form.GivenName, form.MiddleName, form.FamilyName) = SplitName(AboutName);
        if (!CallerCanGoOnForm)
            return;
        var nobody = string.IsNullOrWhiteSpace(form.RequesterGivenName) && string.IsNullOrWhiteSpace(form.RequesterFamilyName);
        if (nobody && !string.IsNullOrWhiteSpace(CallerName))
            (form.RequesterGivenName, form.RequesterFamilyName) = SplitRequester(CallerName);
        if ((nobody || CallerIsRequester) && string.IsNullOrWhiteSpace(form.RequesterPhone) && !string.IsNullOrWhiteSpace(CallerPhone))
            form.RequesterPhone = CallerPhone.Trim();
    }

    /// <summary>The first word, the last word and what is between; "Family, Given" is turned around.</summary>
    internal static (string? Given, string? Middle, string? Family) SplitName(string name)
    {
        var parts = name.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        // "Person, Jr.": the suffix belongs with the last name, comma or not.
        var suffix = parts.Count > 1 && IsSuffix(parts[^1]) ? parts[^1] : null;
        if (suffix is not null)
            parts.RemoveAt(parts.Count - 1);
        var text = parts.Count > 1 ? $"{string.Join(' ', parts[1..])} {parts[0]}" : string.Concat(parts);
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (suffix is null && words.Count > 2 && IsSuffix(words[^1]))
        {
            suffix = words[^1];
            words.RemoveAt(words.Count - 1);
        }
        if (suffix is not null && words.Count > 1)
            words[^1] = $"{words[^1]} {suffix}";
        return words.Count switch
        {
            0 => (null, null, null),
            1 => (Limit(words[0], 100), null, null),
            2 => (Limit(words[0], 100), null, Limit(words[1], 100)),
            _ => (Limit(words[0], 100), Limit(string.Join(' ', words[1..^1]), 100), Limit(words[^1], 100)),
        };
    }

    private static bool IsSuffix(string word) => word.TrimEnd('.').ToUpperInvariant() is "JR" or "SR" or "II" or "III" or "IV";

    private static string Limit(string text, int length) => text.Length > length ? text[..length] : text;

    /// <summary>Links the caller to a person record, or clears the link (the name and phone as given stay).</summary>
    public void SetCallerPerson(Guid? personId, string? name)
    {
        CallerPersonId = personId;
        LoadProperty(CallerPersonNameProperty, personId is null ? null : name);
    }

    /// <summary>Closes the inquiry; the reason is kept in its status history.</summary>
    public void Close(string? reason) => ChangeStatus(InquiryValues.StatusClosed, reason);

    /// <summary>Reopens a closed inquiry, for example when new information arrives (INQ-8).</summary>
    public void Reopen(string? reason) => ChangeStatus(InquiryValues.StatusOpen, reason);

    /// <remarks>
    /// A reason is required: it is what the status history records (INQ-8). Closing a closed
    /// inquiry (or reopening an open one) is refused, so the history never repeats a status.
    /// </remarks>
    private void ChangeStatus(string status, string? reason)
    {
        if (!CanWriteProperty(StatusProperty))
            throw new Csla.Security.SecurityException("You can't change this inquiry.");
        if (Status == status)
            throw new InvalidOperationException(status == InquiryValues.StatusClosed ? "The inquiry is already closed." : "The inquiry is already open.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Say why the inquiry is being closed or reopened.", nameof(reason));
        SetProperty(StatusProperty, status);
        SetProperty(StatusChangeReasonProperty, reason.Trim());
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NotInFutureRule(ReceivedAtProperty, "The time received can't be in the future."));
        BusinessRules.AddRule(new ChosenRule(TypeIdProperty, "Choose a type."));
        BusinessRules.AddRule(new StaysATipRule(TypeIdProperty, TypeCodeProperty, AttachToCaseIdProperty));
        BusinessRules.AddRule(new OneOfRule(ChannelProperty, InquiryValues.Channels, allowEmpty: true, "Choose how they contacted us."));
        BusinessRules.AddRule(new OneOfRule(DescriptionSourceProperty, InquiryValues.Sources, allowEmpty: true, "Choose where this came from."));
        foreach (var caller in new Csla.Core.IPropertyInfo[] { CallerNameProperty, CallerPhoneProperty, CallerPersonIdProperty, CallerPersonNameProperty })
        {
            BusinessRules.AddRule(new SourceVisible(AuthorizationActions.ReadProperty, caller, SourceHiddenProperty));
            BusinessRules.AddRule(new SourceVisible(AuthorizationActions.WriteProperty, caller, SourceHiddenProperty));
        }
    }

    /// <summary>TIP-6: a tip recorded from a case is attached to it as it is saved, so it stays a tip.</summary>
    private sealed class StaysATipRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _code;
        private readonly Csla.Core.IPropertyInfo _case;

        public StaysATipRule(Csla.Core.IPropertyInfo type, Csla.Core.IPropertyInfo code, Csla.Core.IPropertyInfo forCase)
            : base(type)
        {
            _code = code;
            _case = forCase;
            InputProperties.Add(type);
            InputProperties.Add(code);
            InputProperties.Add(forCase);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_case] is Guid && context.InputPropertyValues[_code] as string != InquiryValues.TypeTip)
                context.AddErrorResult("Recorded from a case, this is a tip: choose Tip, or record it from the inquiries page instead.");
        }
    }

    /// <summary>TIP-2: the caller of a source-protected tip only for those who may see the source.</summary>
    private sealed class SourceVisible : AuthorizationRule
    {
        private readonly Csla.Core.IPropertyInfo _hidden;

        public SourceVisible(AuthorizationActions action, Csla.Core.IPropertyInfo caller, Csla.Core.IPropertyInfo hidden)
            : base(action, caller)
        {
            _hidden = hidden;
            CacheResult = false;
        }

        protected override void Execute(IAuthorizationContext context)
            => context.HasPermission = context.Target is not null && ReadProperty(context.Target, _hidden) is false;
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        // Which inquiries a user may see or change is decided in SQL (mcm.can_see_inquiry).
        BusinessRules.AddRule(typeof(InquiryEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(InquiryEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(InquiryEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    [Create]
    private async Task Create(
        [Inject] IInquiryDal dal,
        [Inject] IChildDataPortal<HelpRequestEdit> helpPortal,
        [Inject] IChildDataPortal<TipEdit> tipPortal,
        [Inject] IChildDataPortal<IntakeFormEdit> formPortal,
        [Inject] IChildDataPortal<LinkedInquiryList> linkedPortal)
    {
        var unclassified = (await dal.ListTypesAsync()).First(t => t.Code == InquiryValues.TypeUnclassified);
        LoadProperty(ReceivedAtProperty, TruncateToMinute(DateTimeOffset.UtcNow));
        LoadProperty(TypeIdProperty, unclassified.Id);
        LoadProperty(TypeCodeProperty, unclassified.Code);
        LoadProperty(TypeNameProperty, unclassified.Name);
        LoadProperty(FirstTypeNameProperty, unclassified.Name);
        LoadProperty(StatusProperty, InquiryValues.StatusOpen);
        LoadProperty(HelpRequestProperty, await helpPortal.CreateChildAsync());
        LoadProperty(TipProperty, await tipPortal.CreateChildAsync());
        LoadProperty(IntakeFormProperty, await formPortal.CreateChildAsync());
        LoadProperty(LinkedProperty, await linkedPortal.CreateChildAsync());
        await BusinessRules.CheckRulesAsync();
    }

    /// <summary>
    /// A second inquiry from the same call (INQ-9): same caller and time, linked to the first.
    /// </summary>
    [Create]
    private async Task CreateFromCall(
        Guid relatedInquiryId,
        [Inject] IInquiryDal dal,
        [Inject] IChildDataPortal<HelpRequestEdit> helpPortal,
        [Inject] IChildDataPortal<TipEdit> tipPortal,
        [Inject] IChildDataPortal<IntakeFormEdit> formPortal,
        [Inject] IChildDataPortal<LinkedInquiryList> linkedPortal)
    {
        await Create(dal, helpPortal, tipPortal, formPortal, linkedPortal);
        var first = await dal.GetAsync(relatedInquiryId)
            ?? throw new RecordNotFoundException("The first inquiry doesn't exist, or you can't see it.");
        LoadProperty(RelatedInquiryIdProperty, first.Id);
        LoadProperty(ReceivedAtProperty, first.ReceivedAt);
        LoadProperty(BackEnteredProperty, first.BackEntered);
        LoadProperty(ChannelProperty, first.Channel);
        // TIP-2: a protected source is never copied to an inquiry that doesn't protect it.
        if (first.Tip is not { SourceProtected: true } && !first.SourceHidden)
        {
            LoadProperty(CallerNameProperty, first.CallerName);
            LoadProperty(CallerPhoneProperty, first.CallerPhone);
            LoadProperty(CallerPersonIdProperty, first.CallerPersonId);
            LoadProperty(CallerPersonNameProperty, first.CallerPersonName);
        }
        LoadProperty(LinkedProperty, await linkedPortal.FetchChildAsync(
            (IReadOnlyList<LinkedInquiryData>)[new LinkedInquiryData(first.Id, first.Number, first.TypeName)]));
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(
        Guid id,
        [Inject] IInquiryDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<HelpRequestEdit> helpPortal,
        [Inject] IChildDataPortal<TipEdit> tipPortal,
        [Inject] IChildDataPortal<IntakeFormEdit> formPortal,
        [Inject] IChildDataPortal<LinkedInquiryList> linkedPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "inquiry", RecordIds: [id], Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This inquiry doesn't exist, or you can't see it.");
        }

        LoadProperty(IdProperty, data.Id);
        LoadProperty(NumberProperty, data.Number);
        LoadProperty(ReceivedAtProperty, data.ReceivedAt);
        LoadProperty(BackEnteredProperty, data.BackEntered);
        LoadProperty(ChannelProperty, data.Channel);
        LoadProperty(TypeIdProperty, data.TypeId);
        LoadProperty(TypeCodeProperty, data.TypeCode);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(FirstTypeNameProperty, data.FirstTypeName);
        LoadProperty(RecordedAtProperty, data.RecordedAt);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
        LoadProperty(CallerNameProperty, data.CallerName);
        LoadProperty(CallerPhoneProperty, data.CallerPhone);
        LoadProperty(CallerPersonIdProperty, data.CallerPersonId);
        LoadProperty(CallerPersonNameProperty, data.CallerPersonName);
        LoadProperty(SourceHiddenProperty, data.SourceHidden);
        LoadProperty(AboutNameProperty, data.AboutName);
        LoadProperty(AboutAgeProperty, data.AboutAge);
        LoadProperty(PoliceAgencyProperty, data.PoliceAgency);
        LoadProperty(PoliceCaseNumberProperty, data.PoliceCaseNumber);
        LoadProperty(DescriptionProperty, data.Description);
        LoadProperty(DescriptionSourceProperty, data.DescriptionSource);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(RelatedInquiryIdProperty, data.RelatedInquiryId);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(HelpRequestProperty, await helpPortal.FetchChildAsync(data.HelpRequest ?? HelpRequestEdit.None));
        LoadProperty(TipProperty, await tipPortal.FetchChildAsync(data.Tip ?? TipEdit.None));
        LoadProperty(IntakeFormProperty, await formPortal.FetchChildAsync(data.IntakeForm ?? IntakeFormData.None, data.IntakeForm is not null));
        LoadProperty(LinkedProperty, await linkedPortal.FetchChildAsync(data.Linked));

        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "inquiry", RecordIds: [id]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IInquiryDal dal, [Inject] ITipCaseDal tipCases, [Inject] IDalSessionFactory sessions)
    {
        StartForm();
        NameFromForm();
        await using var session = await sessions.BeginAsync();
        var result = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, result.Id);
        LoadProperty(NumberProperty, result.Number);
        LoadProperty(RecordedAtProperty, result.RecordedAt);
        LoadProperty(FirstTypeNameProperty, ReadProperty(TypeNameProperty));
        await FieldManager.UpdateChildrenAsync(result.Id);
        await dal.EnsureSourceNotOnFormAsync(result.Id);
        // Attaching alerts the case's people (TIP-6); if it is refused, nothing is saved.
        if (ReadProperty(AttachToCaseIdProperty) is { } caseId)
        {
            if (ReadProperty(TypeCodeProperty) != InquiryValues.TypeTip)
                throw new ChangeRefusedException("Recorded from a case, this is saved as a tip.");
            await tipCases.AttachAsync(result.Id, caseId);
        }
        LoadProperty(AttachToCaseIdProperty, null);
        LoadProperty(VersionProperty, result.Version);
        LoadProperty(StatusChangeReasonProperty, null);
        await session.CommitAsync();
    }

    [Update]
    private async Task Update([Inject] IInquiryDal dal, [Inject] IDalSessionFactory sessions)
    {
        // The inquiry row is always updated, so the version check covers its tabs too.
        StartForm();
        NameFromForm();
        await using var session = await sessions.BeginAsync();
        var version = await dal.UpdateAsync(ToData(), ReadProperty(StatusChangeReasonProperty));
        await FieldManager.UpdateChildrenAsync(ReadProperty(IdProperty));
        await dal.EnsureSourceNotOnFormAsync(ReadProperty(IdProperty));
        LoadProperty(VersionProperty, version);
        LoadProperty(StatusChangeReasonProperty, null);
        await session.CommitAsync();
    }

    /// <summary>Made an intake by choosing the type, its form starts from the call too.</summary>
    private void StartForm()
    {
        if (ReadProperty(TypeCodeProperty) == InquiryValues.TypeIntake && !ReadProperty(FormStartedProperty) && !ReadProperty(IntakeFormProperty).IsStored)
            CopyToForm();
    }

    /// <summary>The lists show who an inquiry is about: with only the intake form's name, that one.</summary>
    private void NameFromForm()
    {
        var form = ReadProperty(IntakeFormProperty);
        var about = ReadProperty(AboutNameProperty)?.Trim();
        // Corrected on the form, it is corrected here too, unless the inquiry says something else.
        if ((string.IsNullOrEmpty(about) || about == Limit(form.StoredName, 200)) && form.FullName is { Length: > 0 } name)
            LoadProperty(AboutNameProperty, Limit(name, 200));
    }

    private InquiryData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(NumberProperty), ReadProperty(ReceivedAtProperty),
        HelpRequestEdit.Blank(ReadProperty(ChannelProperty)), ReadProperty(TypeIdProperty), ReadProperty(TypeCodeProperty),
        ReadProperty(TypeNameProperty), ReadProperty(FirstTypeNameProperty), ReadProperty(RecordedAtProperty), null,
        HelpRequestEdit.Clean(ReadProperty(CallerNameProperty)), HelpRequestEdit.Clean(ReadProperty(CallerPhoneProperty)),
        ReadProperty(CallerPersonIdProperty), null,
        HelpRequestEdit.Clean(ReadProperty(AboutNameProperty)), HelpRequestEdit.Clean(ReadProperty(AboutAgeProperty)),
        HelpRequestEdit.Clean(ReadProperty(PoliceAgencyProperty)), HelpRequestEdit.Clean(ReadProperty(PoliceCaseNumberProperty)),
        HelpRequestEdit.Clean(ReadProperty(DescriptionProperty)), HelpRequestEdit.Blank(ReadProperty(DescriptionSourceProperty)),
        ReadProperty(StatusProperty), ReadProperty(RelatedInquiryIdProperty), ReadProperty(VersionProperty),
        null, null, [], BackEntered: ReadProperty(BackEnteredProperty));

    private static DateTimeOffset TruncateToMinute(DateTimeOffset value)
        => new(value.Year, value.Month, value.Day, value.Hour, value.Minute, 0, value.Offset);
}
