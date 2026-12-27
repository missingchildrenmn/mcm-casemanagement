using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

// Signed consent forms (PER-9, CASE-20, CASE-21, CASE-27, CASE-28, CASE-32). Checked again in SQL.

/// <summary>A consent form as the case page lists it.</summary>
[CslaImplementProperties]
public partial class ConsentInfo : ReadOnlyBase<ConsentInfo>
{
    public partial Guid Id { get; private set; }
    public partial string SubjectName { get; private set; }
    public partial string SignedByName { get; private set; }
    public partial string Authority { get; private set; }
    public partial DateTime SignedOn { get; private set; }

    /// <summary>The services it covers, by name, separated by commas.</summary>
    public partial string Services { get; private set; }

    public partial bool IsCurrent { get; private set; }
    public partial bool SubjectIsAdult { get; private set; }
    public partial int FileCount { get; private set; }
    public partial DateTime? VerifiedAt { get; private set; }
    public partial DateTime? WithdrawnAt { get; private set; }

    /// <summary>How the signature was validated (CASE-32), or null when that isn't recorded yet.</summary>
    public partial string? ValidationMethod { get; private set; }

    /// <summary>Limits on media use given in writing (PER-9), if any.</summary>
    public partial string? MediaRestrictions { get; private set; }

    public bool IsWithdrawn => WithdrawnAt is not null;

    /// <summary>What still keeps it from counting, or null when it counts (CASE-20, CASE-28, CASE-32).</summary>
    public string? Missing => ConsentRules.Missing(IsCurrent, IsWithdrawn, SubjectIsAdult, Authority, FileCount, VerifiedAt is not null,
        !string.IsNullOrEmpty(ValidationMethod));

    [FetchChild]
    private void FetchChild(ConsentSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(SubjectNameProperty, data.SubjectName);
        LoadProperty(SignedByNameProperty, data.SignedByName);
        LoadProperty(AuthorityProperty, data.Authority);
        LoadProperty(SignedOnProperty, data.SignedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ServicesProperty, string.Join(", ", data.Services));
        LoadProperty(IsCurrentProperty, data.IsCurrent);
        LoadProperty(SubjectIsAdultProperty, data.SubjectIsAdult);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(VerifiedAtProperty, data.VerifiedAt);
        LoadProperty(WithdrawnAtProperty, data.WithdrawnAt);
        LoadProperty(ValidationMethodProperty, data.ValidationMethod);
        LoadProperty(MediaRestrictionsProperty, data.MediaRestrictions);
    }
}

public partial class ConsentList : ReadOnlyListBase<ConsentList, ConsentInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ConsentSummaryData> rows, [Inject] IChildDataPortal<ConsentInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Wording shared by the list and the form.</summary>
public static class ConsentRules
{
    public static readonly IReadOnlyList<(string Value, string Display)> Authorities =
        [.. ConsentAuthorities.All.Select(a => (a, ConsentAuthorities.DisplayName(a)))];

    public static readonly IReadOnlyList<(string Value, string Display)> Validations =
        [.. ConsentValidations.All.Select(v => (v, ConsentValidations.DisplayName(v)))];

    /// <summary>Why a form doesn't count yet, or null when it does.</summary>
    public static string? Missing(bool isCurrent, bool withdrawn, bool adult, string authority, int fileCount, bool verified, bool validated)
    {
        if (isCurrent)
            return null;
        if (withdrawn)
            return "Withdrawn";
        var missing = new List<string>();
        if (adult && !ConsentAuthorities.IsLegal(authority))
            missing.Add("signed by someone with legal authority");
        if (!validated)
            missing.Add("the signature validated by a notary or a selfie with government ID");
        if (adult && fileCount == 0)
            missing.Add("the legal documents attached");
        if (!verified)
            missing.Add("a check by someone at MCM");
        return missing.Count == 0 ? null
            : (adult ? "Adult: needs " : "Needs ") + string.Join(", ", missing) + (adult ? " (CASE-20, CASE-32)" : " (CASE-32)");
    }
}

/// <summary>One choice on the consent form: a person on the case, or a service.</summary>
[CslaImplementProperties]
public partial class ConsentChoiceInfo : ReadOnlyBase<ConsentChoiceInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }

    /// <summary>subject, signer or service.</summary>
    public partial string Group { get; private set; }

    /// <summary>For a subject: an adult (CASE-18). For a service: retired.</summary>
    public partial bool Flag { get; private set; }

    [FetchChild]
    private void FetchChild(Guid id, string name, string group, bool flag)
    {
        LoadProperty(IdProperty, id);
        LoadProperty(NameProperty, name);
        LoadProperty(GroupProperty, group);
        LoadProperty(FlagProperty, flag);
    }
}

public partial class ConsentChoiceList : ReadOnlyListBase<ConsentChoiceList, ConsentChoiceInfo>
{
    public const string SubjectGroup = "subject";
    public const string SignerGroup = "signer";
    public const string ServiceGroup = "service";

    public IEnumerable<ConsentChoiceInfo> InGroup(string group) => this.Where(c => c.Group == group);

    [FetchChild]
    private async Task FetchChild(ConsentChoicesData data, [Inject] IChildDataPortal<ConsentChoiceInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var p in data.Subjects)
                Add(await childPortal.FetchChildAsync(p.PersonId, p.Name, SubjectGroup, p.IsAdult));
            foreach (var p in data.Signers)
                Add(await childPortal.FetchChildAsync(p.PersonId, p.Role is null ? p.Name : $"{p.Name} ({ParticipantRoles.DisplayName(p.Role)})", SignerGroup, false));
            foreach (var s in data.Services)
                Add(await childPortal.FetchChildAsync(s.Id, s.Name, ServiceGroup, s.Retired));
        }
        IsReadOnly = true;
    }
}

/// <summary>Records or changes a signed consent form (PER-9).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ConsentEdit : BusinessBase<ConsentEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid CaseId { get; private set; }
    public partial string CaseNumber { get; private set; }

    /// <summary>The subject it is for, as a Guid string (for the drop-down).</summary>
    [Display(Name = "For")]
    public partial string? SubjectPersonId { get; set; }

    [Display(Name = "Signed by")]
    public partial string? SignedByPersonId { get; set; }

    [Display(Name = "Relationship or authority")]
    public partial string? Authority { get; set; }

    [Display(Name = "What the authority is")]
    [StringLength(500)]
    public partial string? AuthorityNote { get; set; }

    [Display(Name = "Date signed")]
    public partial DateTime? SignedOn { get; set; }

    [Display(Name = "Notes")]
    [StringLength(4000)]
    public partial string? Notes { get; set; }

    /// <summary>The services it covers, as Guid strings separated by commas (CASE-27).</summary>
    [Display(Name = "Services it covers")]
    public partial string ServiceIds { get; set; }

    /// <summary>How the signature was validated (CASE-32); the form can be recorded before that is done.</summary>
    [Display(Name = "Signature validated by")]
    public partial string? ValidationMethod { get; set; }

    // The form's notary block, kept for a notarized form only.

    [Display(Name = "Date notarized")]
    public partial DateTime? NotarizedOn { get; set; }

    [Display(Name = "State")]
    public partial string? NotaryState { get; set; }

    [Display(Name = "County")]
    public partial string? NotaryCounty { get; set; }

    [Display(Name = "Notary's name")]
    public partial string? NotaryName { get; set; }

    [Display(Name = "Notary's title")]
    public partial string? NotaryTitle { get; set; }

    [Display(Name = "Commission expires")]
    public partial DateTime? NotaryCommissionExpires { get; set; }

    /// <summary>The form allows media use of the person's name, image and story unless restricted in writing (PER-9).</summary>
    [Display(Name = "Restrictions on media use")]
    [StringLength(2000)]
    public partial string? MediaRestrictions { get; set; }

    public partial ConsentChoiceList Choices { get; private set; }

    public partial string? RecordedBy { get; private set; }
    public partial DateTime? RecordedAt { get; private set; }
    public partial string? VerifiedBy { get; private set; }
    public partial DateTime? VerifiedAt { get; private set; }
    public partial DateTime? WithdrawnAt { get; private set; }
    public partial string? WithdrawnBy { get; private set; }
    public partial string? WithdrawalNote { get; private set; }
    public partial bool IsCurrent { get; private set; }
    public partial bool SubjectIsAdult { get; private set; }
    public partial int FileCount { get; private set; }

    /// <summary>The user may change the form: they may change the case, and it isn't withdrawn.</summary>
    public partial bool CanChange { get; private set; }

    public partial long Version { get; private set; }

    public bool IsWithdrawn => WithdrawnAt is not null;

    public IReadOnlyList<Guid> Services =>
        [.. ServiceIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];

    public bool Covers(Guid serviceId) => Services.Contains(serviceId);

    public void SetCovers(Guid serviceId, bool covers)
    {
        var list = Services.Where(s => s != serviceId).ToList();
        if (covers)
            list.Add(serviceId);
        ServiceIds = string.Join(',', list);
    }

    /// <summary>The chosen subject is an adult (CASE-18), so a legal authority and documents are needed (CASE-20).</summary>
    public bool ForAdult => Guid.TryParse(SubjectPersonId, out var id)
        && Choices.InGroup(ConsentChoiceList.SubjectGroup).Any(c => c.Id == id && c.Flag);

    public string? Missing => ConsentRules.Missing(IsCurrent, IsWithdrawn, SubjectIsAdult, ReadProperty(AuthorityProperty) ?? string.Empty,
        FileCount, VerifiedAt is not null, !string.IsNullOrEmpty(ReadProperty(ValidationMethodProperty)));

    /// <summary>Notarized, so the notary block is kept.</summary>
    public bool IsNotarized => ValidationMethod == ConsentValidations.Notary;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(SubjectPersonIdProperty) { MessageText = "Choose who the form is for." });
        BusinessRules.AddRule(new Required(SignedByPersonIdProperty) { MessageText = "Choose who signed it." });
        BusinessRules.AddRule(new Required(AuthorityProperty) { MessageText = "Choose the signer's relationship or authority." });
        BusinessRules.AddRule(new Required(SignedOnProperty) { MessageText = "Give the date it was signed." });
        BusinessRules.AddRule(new Required(ServiceIdsProperty) { MessageText = "Choose the services it covers (CASE-27)." });
        BusinessRules.AddRule(new AuthorityRules(AuthorityProperty, AuthorityNoteProperty, SubjectPersonIdProperty));
        BusinessRules.AddRule(new Dependency(SubjectPersonIdProperty, AuthorityProperty));
        BusinessRules.AddRule(new Dependency(AuthorityNoteProperty, AuthorityProperty));
        BusinessRules.AddRule(new NotSamePerson(SignedByPersonIdProperty, SubjectPersonIdProperty));
        BusinessRules.AddRule(new Dependency(SubjectPersonIdProperty, SignedByPersonIdProperty));
        BusinessRules.AddRule(new NotInFuture(SignedOnProperty));
        BusinessRules.AddRule(new NotaryBlockRule(NotarizedOnProperty, ValidationMethodProperty, SignedOnProperty,
            "Give the date it was notarized.", "The date notarized can't be before the date signed.",
            "The date notarized can't be in the future."));
        BusinessRules.AddRule(new NotaryBlockRule(NotaryStateProperty, ValidationMethodProperty, null, "Give the state from the notary's block.", null));
        // Checked only for a notarized form: otherwise the fields are hidden and couldn't be corrected.
        foreach (var text in new Csla.Core.IPropertyInfo[] { NotaryStateProperty, NotaryCountyProperty, NotaryNameProperty, NotaryTitleProperty })
            BusinessRules.AddRule(new NotaryTextLength(text, ValidationMethodProperty, 200));
        BusinessRules.AddRule(new NotaryBlockRule(NotaryCommissionExpiresProperty, ValidationMethodProperty, NotarizedOnProperty,
            null, "The commission had expired when the form was notarized."));
        BusinessRules.AddRule(new Dependency(ValidationMethodProperty, NotarizedOnProperty, NotaryCommissionExpiresProperty,
            NotaryStateProperty, NotaryCountyProperty, NotaryNameProperty, NotaryTitleProperty));
        BusinessRules.AddRule(new Dependency(SignedOnProperty, NotarizedOnProperty));
        BusinessRules.AddRule(new Dependency(NotarizedOnProperty, NotaryCommissionExpiresProperty));
    }

    /// <summary>"Other" says what the authority is; an adult's signer needs a legal authority (CASE-20).</summary>
    private sealed class AuthorityRules : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _note;

        public AuthorityRules(Csla.Core.IPropertyInfo authority, Csla.Core.IPropertyInfo note, Csla.Core.IPropertyInfo subject)
            : base(authority)
        {
            _note = note;
            InputProperties.Add(authority);
            InputProperties.Add(note);
            InputProperties.Add(subject);
        }

        protected override void Execute(IRuleContext context)
        {
            var authority = context.InputPropertyValues[PrimaryProperty!] as string;
            if (authority == ConsentAuthorities.Other && string.IsNullOrWhiteSpace(context.InputPropertyValues[_note] as string))
                context.AddErrorResult("Say what the authority is.");
            else if (authority == ConsentAuthorities.Parent && context.Target is ConsentEdit { ForAdult: true })
                context.AddErrorResult("For an adult, the form must be signed by someone with legal authority for them (CASE-20).");
        }
    }

    private sealed class NotSamePerson : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _other;

        public NotSamePerson(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo other)
            : base(primary)
        {
            _other = other;
            InputProperties.Add(primary);
            InputProperties.Add(other);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is string signer && signer.Length > 0
                && signer == context.InputPropertyValues[_other] as string)
                context.AddErrorResult("The signer is someone with authority for the person, not the person themselves.");
        }
    }

    /// <summary>
    /// For a notarized form, a notary block entry is given (when required), no earlier than another
    /// date and not in the future (CASE-32). Otherwise the block is hidden and not saved, so
    /// these rules don't keep the form from being saved.
    /// </summary>
    private sealed class NotaryBlockRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _method;
        private readonly Csla.Core.IPropertyInfo? _notBefore;
        private readonly string? _missing;
        private readonly string? _tooEarly;
        private readonly string? _inFuture;

        public NotaryBlockRule(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo method, Csla.Core.IPropertyInfo? notBefore,
            string? missing, string? tooEarly, string? inFuture = null)
            : base(primary)
        {
            _method = method;
            _notBefore = notBefore;
            _missing = missing;
            _tooEarly = tooEarly;
            _inFuture = inFuture;
            InputProperties.Add(primary);
            InputProperties.Add(method);
            if (notBefore is not null)
                InputProperties.Add(notBefore);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_method] as string != ConsentValidations.Notary)
                return;
            var value = context.InputPropertyValues[PrimaryProperty!];
            if (value is null || value is string text && string.IsNullOrWhiteSpace(text))
            {
                if (_missing is not null)
                    context.AddErrorResult(_missing);
            }
            else if (_notBefore is not null && _tooEarly is not null && value is DateTime date
                     && context.InputPropertyValues[_notBefore] is DateTime earliest && date.Date < earliest.Date)
            {
                context.AddErrorResult(_tooEarly);
            }
            else if (_inFuture is not null && value is DateTime day && DateOnly.FromDateTime(day) > McmTime.LocalDate(DateTimeOffset.UtcNow))
            {
                context.AddErrorResult(_inFuture);
            }
        }
    }

    private sealed class NotaryTextLength : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _method;
        private readonly int _max;

        public NotaryTextLength(Csla.Core.IPropertyInfo primary, Csla.Core.IPropertyInfo method, int max)
            : base(primary)
        {
            _method = method;
            _max = max;
            InputProperties.Add(primary);
            InputProperties.Add(method);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_method] as string == ConsentValidations.Notary
                && context.InputPropertyValues[PrimaryProperty!] is string text && text.Length > _max)
                context.AddErrorResult($"{PrimaryProperty!.FriendlyName} can be at most {_max} characters.");
        }
    }

    private sealed class NotInFuture : BusinessRule
    {
        public NotInFuture(Csla.Core.IPropertyInfo primary)
            : base(primary)
        {
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime date && DateOnly.FromDateTime(date) > McmTime.LocalDate(DateTimeOffset.UtcNow))
                context.AddErrorResult("The date signed can't be in the future.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ConsentEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(ConsentEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director, McmRoles.CaseWorker));
        BusinessRules.AddRule(typeof(ConsentEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));
    }

    [Create]
    private async Task Create(Guid caseId, [Inject] IConsentDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConsentChoiceList> choicesPortal)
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
        LoadProperty(ChoicesProperty, await choicesPortal.FetchChildAsync(choices));
        // With one subject, the form is for them.
        LoadProperty(SubjectPersonIdProperty, choices.Subjects.Count == 1 ? choices.Subjects[0].PersonId.ToString() : null);
        LoadProperty(SignedByPersonIdProperty, null);
        LoadProperty(AuthorityProperty, null);
        LoadProperty(AuthorityNoteProperty, null);
        LoadProperty(SignedOnProperty, null);
        LoadProperty(NotesProperty, null);
        LoadProperty(ServiceIdsProperty, string.Empty);
        LoadValidation(null, null, null);
        LoadProperty(CanChangeProperty, true);
        // The form shows the case's people.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: [caseId], CaseId: caseId,
            Detail: "new consent form"));
        await LogPeopleAsync(audit, caseId, choices);
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid consentId, [Inject] IConsentDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<ConsentChoiceList> choicesPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(consentId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "consent", RecordIds: [consentId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That consent form doesn't exist, or you can't see the case.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(CaseNumberProperty, data.CaseNumber);
        LoadProperty(ChoicesProperty, await choicesPortal.FetchChildAsync(data.Choices));
        LoadProperty(SubjectPersonIdProperty, data.SubjectPersonId.ToString());
        LoadProperty(SignedByPersonIdProperty, data.SignedByPersonId.ToString());
        LoadProperty(AuthorityProperty, data.Authority);
        LoadProperty(AuthorityNoteProperty, data.AuthorityNote);
        LoadProperty(SignedOnProperty, data.SignedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(ServiceIdsProperty, string.Join(',', data.ServiceIds));
        LoadValidation(data.ValidationMethod, data.Notary, data.MediaRestrictions);
        LoadProperty(RecordedByProperty, data.RecordedBy);
        LoadProperty(RecordedAtProperty, data.RecordedAt);
        LoadProperty(VerifiedByProperty, data.VerifiedBy);
        LoadProperty(VerifiedAtProperty, data.VerifiedAt);
        LoadProperty(WithdrawnAtProperty, data.WithdrawnAt);
        LoadProperty(WithdrawnByProperty, data.WithdrawnBy);
        LoadProperty(WithdrawalNoteProperty, data.WithdrawalNote);
        LoadProperty(IsCurrentProperty, data.IsCurrent);
        LoadProperty(SubjectIsAdultProperty, data.SubjectIsAdult);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "consent", RecordIds: [data.Id], CaseId: data.CaseId));
        await LogPeopleAsync(audit, data.CaseId, data.Choices);
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    private void LoadValidation(string? method, ConsentNotary? notary, string? mediaRestrictions)
    {
        LoadProperty(ValidationMethodProperty, method);
        LoadProperty(NotarizedOnProperty, notary?.NotarizedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(NotaryStateProperty, notary?.State);
        LoadProperty(NotaryCountyProperty, notary?.County);
        LoadProperty(NotaryNameProperty, notary?.Name);
        LoadProperty(NotaryTitleProperty, notary?.Title);
        LoadProperty(NotaryCommissionExpiresProperty, notary?.CommissionExpires?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(MediaRestrictionsProperty, mediaRestrictions);
    }

    /// <summary>The form shows the names of the case's people: it shows in each person's access report.</summary>
    private static async Task LogPeopleAsync(IAuditDal audit, Guid caseId, ConsentChoicesData choices)
    {
        Guid[] people = [.. choices.Subjects.Concat(choices.Signers).Select(p => p.PersonId).Distinct()];
        if (people.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: people, CaseId: caseId,
                Detail: "consent form"));
    }

    [Insert]
    private async Task Insert([Inject] IConsentDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IConsentDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private ConsentUpdate ToUpdate() => new(
        ReadProperty(IdProperty), ReadProperty(CaseIdProperty),
        Guid.TryParse(ReadProperty(SubjectPersonIdProperty), out var subject) ? subject : Guid.Empty,
        Guid.TryParse(ReadProperty(SignedByPersonIdProperty), out var signer) ? signer : Guid.Empty,
        ReadProperty(AuthorityProperty) ?? string.Empty,
        ReadProperty(AuthorityProperty) == ConsentAuthorities.Other ? ReadProperty(AuthorityNoteProperty) : null,
        DateOnly.FromDateTime(ReadProperty(SignedOnProperty) ?? DateTime.MinValue),
        ReadProperty(NotesProperty), Services, ReadProperty(VersionProperty),
        ReadProperty(ValidationMethodProperty),
        ReadProperty(ValidationMethodProperty) == ConsentValidations.Notary && ReadProperty(NotarizedOnProperty) is { } notarized
            ? new ConsentNotary(DateOnly.FromDateTime(notarized), ReadProperty(NotaryStateProperty) ?? string.Empty,
                ReadProperty(NotaryCountyProperty), ReadProperty(NotaryNameProperty), ReadProperty(NotaryTitleProperty),
                ReadProperty(NotaryCommissionExpiresProperty) is { } expires ? DateOnly.FromDateTime(expires) : null)
            : null,
        ReadProperty(MediaRestrictionsProperty));
}

/// <summary>Records that someone at MCM checked a form, its validation and its documents (PER-9, CASE-20, CASE-32).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class VerifyConsentCommand : CommandBase<VerifyConsentCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(VerifyConsentCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid consentId, [Inject] IConsentDal dal)
    {
        await dal.VerifyAsync(caseId, consentId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Withdraws a consent form, with a note; it stops counting at once (CASE-28).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class WithdrawConsentCommand : CommandBase<WithdrawConsentCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(WithdrawConsentCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director, McmRoles.CaseWorker));

    [Execute]
    private async Task Execute(Guid caseId, Guid consentId, string note, [Inject] IConsentDal dal)
    {
        await dal.WithdrawAsync(caseId, consentId, note);
        LoadProperty(DoneProperty, true);
    }
}
