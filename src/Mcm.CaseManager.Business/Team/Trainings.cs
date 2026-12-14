using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Team;

/// <summary>
/// A person's trainings and certifications (TEAM-13). Directors and the person see them in full;
/// only Directors change them, never their own (TEAM-14); both checked again in SQL.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TrainingRecordsEdit : BusinessBase<TrainingRecordsEdit>
{
    public partial Guid PersonId { get; private set; }

    public partial PersonTrainingList Trainings { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        // Anyone may ask (a team member reads their own, whatever their role); SQL decides.
        BusinessRules.AddRule(typeof(TrainingRecordsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));
        BusinessRules.AddRule(typeof(TrainingRecordsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    /// <param name="personId">The person, or <see cref="Guid.Empty"/> for the signed-in user's own record.</param>
    [Fetch]
    private async Task Fetch(
        Guid personId,
        [Inject] ITrainingDal dal,
        [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PersonTrainingList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        if (personId == Guid.Empty)
            personId = await dal.GetOwnPersonIdAsync()
                ?? throw new RecordNotFoundException("Your sign-in isn't linked to a person record yet. Ask the Administrator.");
        var rows = await dal.GetForPersonAsync(personId);
        if (rows is null)
        {
            await session.CommitAsync();
            throw new RecordNotFoundException("These trainings don't exist, or you can't see them.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(TrainingsProperty, await listPortal.FetchChildAsync(rows));
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId], Detail: "trainings"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ITrainingDal dal, [Inject] IDalSessionFactory sessions)
    {
        var personId = ReadProperty(PersonIdProperty);
        await using var session = await sessions.BeginAsync();
        await dal.EnsureCanEditAsync(personId);
        await FieldManager.UpdateChildrenAsync(personId);
        await session.CommitAsync();
    }
}

/// <summary>One training or certification held (TEAM-13).</summary>
[CslaImplementProperties]
public partial class PersonTrainingEdit : BusinessBase<PersonTrainingEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Training or certification")]
    public partial Guid TrainingTypeId { get; set; }

    public partial string TypeName { get; private set; }

    public partial string Kind { get; private set; }

    [Display(Name = "Completed")]
    public partial DateTime? CompletedOn { get; set; }

    [Display(Name = "Expires")]
    public partial DateTime? ExpiresOn { get; set; }

    [Display(Name = "Issued by")]
    [StringLength(200)]
    public partial string? Issuer { get; set; }

    [Display(Name = "Certificate number")]
    [StringLength(100)]
    public partial string? CertificateNumber { get; set; }

    [Display(Name = "Notes")]
    [StringLength(1000)]
    public partial string? Notes { get; set; }

    /// <summary>current, expiring, expired or replaced (by a renewal), as last loaded.</summary>
    public partial string Status { get; private set; }

    /// <summary>Row version, so a stale copy can't overwrite another Director's change.</summary>
    public partial long Version { get; private set; }

    /// <summary>How many files (certificate copies) are attached (TEAM-13).</summary>
    public partial int FileCount { get; private set; }

    /// <summary>The expiry date last filled in from the standard validity, while nobody has changed it by hand.</summary>
    [NonSerialized]
    private DateTime? _autoExpiry;

    /// <summary>Chooses the training; the expiry date follows its standard validity unless one is already entered.</summary>
    public void SetType(Guid id, string name, string kind, int? validityMonths)
    {
        TrainingTypeId = id;
        LoadProperty(TypeNameProperty, name);
        LoadProperty(KindProperty, kind);
        ApplyStandardExpiry(validityMonths);
    }

    /// <summary>
    /// Fills in the expiry date from the standard validity when it is empty, or when it was filled
    /// in that way and not changed since (so correcting the completion date moves it too).
    /// </summary>
    public void ApplyStandardExpiry(int? validityMonths)
    {
        var filledByUs = ExpiresOn is null || (_autoExpiry is { } auto && ExpiresOn == auto);
        if (!filledByUs)
            return;
        if (CompletedOn is not { } done || validityMonths is not { } months)
        {
            // Nothing to work it out from any more (no completion date, or a training that
            // doesn't expire): take back what was filled in.
            if (_autoExpiry is not null)
            {
                ExpiresOn = null;
                _autoExpiry = null;
            }
            return;
        }
        var expiry = done.Date.AddMonths(months);
        ExpiresOn = expiry;
        _autoExpiry = expiry;
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new People.ChosenRule(TrainingTypeIdProperty, "Choose a training, or remove this row."));
        BusinessRules.AddRule(new Required(CompletedOnProperty) { MessageText = "Enter the date it was completed." });
        BusinessRules.AddRule(new ExpiryRule(ExpiresOnProperty, CompletedOnProperty));
        BusinessRules.AddRule(new Dependency(CompletedOnProperty, ExpiresOnProperty));
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(TypeNameProperty, string.Empty);
        LoadProperty(KindProperty, "training");
        LoadProperty(StatusProperty, TrainingStatus.Current);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(PersonTrainingData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TrainingTypeIdProperty, data.TrainingTypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(CompletedOnProperty, data.CompletedOn.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ExpiresOnProperty, data.ExpiresOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(IssuerProperty, data.Issuer);
        LoadProperty(CertificateNumberProperty, data.CertificateNumber);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(FileCountProperty, data.FileCount);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid personId, [Inject] ITrainingDal dal)
        => LoadProperty(IdProperty, await dal.InsertAsync(personId, ToData()));

    [UpdateChild]
    private async Task UpdateChild(Guid personId, [Inject] ITrainingDal dal)
        => await dal.UpdateAsync(personId, ToData());

    [DeleteSelfChild]
    private async Task DeleteSelfChild(Guid personId, [Inject] ITrainingDal dal)
        => await dal.DeleteAsync(personId, ReadProperty(IdProperty), ReadProperty(VersionProperty));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private PersonTrainingData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(TrainingTypeIdProperty), ReadProperty(TypeNameProperty), ReadProperty(KindProperty),
        DateOnly.FromDateTime(ReadProperty(CompletedOnProperty) ?? throw new InvalidOperationException("A completion date is required.")),
        ReadProperty(ExpiresOnProperty) is { } e ? DateOnly.FromDateTime(e) : null,
        Clean(ReadProperty(IssuerProperty)), Clean(ReadProperty(CertificateNumberProperty)), Clean(ReadProperty(NotesProperty)),
        ReadProperty(StatusProperty), ReadProperty(VersionProperty));

    private sealed class ExpiryRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _completed;

        public ExpiryRule(Csla.Core.IPropertyInfo expires, Csla.Core.IPropertyInfo completed)
            : base(expires)
        {
            _completed = completed;
            InputProperties.Add(expires);
            InputProperties.Add(completed);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime expires
                && context.InputPropertyValues[_completed] is DateTime completed
                && expires.Date < completed.Date)
                context.AddErrorResult("It can't expire before it was completed.");
        }
    }
}

public partial class PersonTrainingList : BusinessListBase<PersonTrainingList, PersonTrainingEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonTrainingData> rows, [Inject] IChildDataPortal<PersonTrainingEdit> itemPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await itemPortal.FetchChildAsync(row));
        }
    }
}

/// <summary>One training type to choose from, with its kind and standard validity.</summary>
[CslaImplementProperties]
public partial class TrainingTypeInfo : ReadOnlyBase<TrainingTypeInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Definition { get; private set; }
    public partial string Kind { get; private set; }
    public partial int? ValidityMonths { get; private set; }

    [FetchChild]
    private void FetchChild(TrainingTypeData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ValidityMonthsProperty, data.ValidityMonths);
    }
}

/// <summary>The active trainings and certifications (a reference list: reading it is not logged).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TrainingTypeList : ReadOnlyListBase<TrainingTypeList, TrainingTypeInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TrainingTypeList), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    public TrainingTypeInfo? Find(Guid id) => this.FirstOrDefault(t => t.Id == id);

    [Fetch]
    private async Task Fetch([Inject] ITrainingDal dal, [Inject] IChildDataPortal<TrainingTypeInfo> childPortal)
    {
        var rows = await dal.ListTypesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Display text for trainings.</summary>
public static class TrainingText
{
    public static string Status(string status) => status switch
    {
        TrainingStatus.Current => "Current",
        TrainingStatus.Expiring => "Expiring soon",
        TrainingStatus.Expired => "Expired",
        TrainingStatus.Missing => "Missing",
        TrainingStatus.Replaced => "Renewed since",
        _ => status,
    };

    public static string StatusClass(string status) => status switch
    {
        TrainingStatus.Current => "text-bg-success",
        TrainingStatus.Expiring => "text-bg-warning",
        TrainingStatus.Replaced => "text-bg-secondary",
        _ => "text-bg-danger",
    };
}
