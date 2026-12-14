using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// Professionals (PRO-1, PRO-4 to PRO-7): a person's organization connections, the general notes
// on them and the professional directory. Reading needs the intake role (case workers and
// Directors have it), checked in SQL; nothing here reads a case (PRO-7).

/// <summary>One of a person's organization connections (PRO-1).</summary>
[CslaImplementProperties]
public partial class PersonOrganizationInfo : ReadOnlyBase<PersonOrganizationInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid OrganizationId { get; private set; }
    public partial string OrganizationName { get; private set; }
    public partial string OrganizationKind { get; private set; }
    public partial string? Title { get; private set; }
    public partial string? ProfessionalType { get; private set; }
    public partial DateTime? FromOn { get; private set; }
    public partial DateTime? ToOn { get; private set; }
    public partial bool IsCurrent { get; private set; }

    public string OrganizationKindName => OrganizationKinds.DisplayName(OrganizationKind);

    /// <summary>"Detective, Sample County Sheriff" and so on.</summary>
    public string Label => string.Join(", ", new[] { Title ?? ProfessionalType, OrganizationName }.Where(s => !string.IsNullOrWhiteSpace(s)));

    [FetchChild]
    private void FetchChild(PersonOrganizationData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(OrganizationIdProperty, data.OrganizationId);
        LoadProperty(OrganizationNameProperty, data.OrganizationName);
        LoadProperty(OrganizationKindProperty, data.OrganizationKind);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(ProfessionalTypeProperty, data.ProfessionalType);
        LoadProperty(FromOnProperty, data.FromOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ToOnProperty, data.ToOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(IsCurrentProperty, data.IsCurrent);
    }
}

public partial class PersonOrganizationList : ReadOnlyListBase<PersonOrganizationList, PersonOrganizationInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PersonOrganizationData> rows, [Inject] IChildDataPortal<PersonOrganizationInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A general note on a professional (PRO-6).</summary>
[CslaImplementProperties]
public partial class ProfessionalNoteInfo : ReadOnlyBase<ProfessionalNoteInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Text { get; private set; }
    public partial string WrittenBy { get; private set; }
    public partial DateTimeOffset WrittenAt { get; private set; }
    public partial DateTimeOffset? EditedAt { get; private set; }

    /// <summary>The user wrote it or is a Director.</summary>
    public partial bool CanChange { get; private set; }

    [FetchChild]
    private void FetchChild(ProfessionalNoteData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TextProperty, data.Text);
        LoadProperty(WrittenByProperty, data.WrittenBy);
        LoadProperty(WrittenAtProperty, data.WrittenAt);
        LoadProperty(EditedAtProperty, data.EditedAt);
        LoadProperty(CanChangeProperty, data.CanChange);
    }
}

public partial class ProfessionalNoteList : ReadOnlyListBase<ProfessionalNoteList, ProfessionalNoteInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<ProfessionalNoteData> rows, [Inject] IChildDataPortal<ProfessionalNoteInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// A person's organization connections and the notes on them, for their page (PRO-4). Shown on
/// the person's page, whose view is already in the access log; connections and notes hold no
/// client data.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonProfessional : ReadOnlyBase<PersonProfessional>
{
    public partial Guid PersonId { get; private set; }
    public partial PersonOrganizationList Connections { get; private set; }
    public partial ProfessionalNoteList Notes { get; private set; }

    /// <summary>The user may change the person's connections.</summary>
    public partial bool CanEdit { get; private set; }

    /// <summary>Contacts counted from what is recorded and visible to the user (PRO-2, PRO-4).</summary>
    public partial int ContactCases { get; private set; }
    public partial int ContactReferrals { get; private set; }
    public partial int ContactActivities { get; private set; }
    public partial DateTime? FirstContact { get; private set; }
    public partial DateTime? LastContact { get; private set; }

    public int ContactTotal => ContactCases + ContactReferrals + ContactActivities;

    public bool IsProfessional => Connections.Count > 0;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PersonProfessional), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IProfessionalDal dal,
        [Inject] IChildDataPortal<PersonOrganizationList> connectionPortal, [Inject] IChildDataPortal<ProfessionalNoteList> notePortal)
    {
        var data = await dal.GetForPersonAsync(personId)
            ?? throw new RecordNotFoundException("That person doesn't exist, or you can't see them.");
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(ConnectionsProperty, await connectionPortal.FetchChildAsync(data.Connections));
        LoadProperty(NotesProperty, await notePortal.FetchChildAsync(data.Notes));
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(ContactCasesProperty, data.Contacts.Cases);
        LoadProperty(ContactReferralsProperty, data.Contacts.Referrals);
        LoadProperty(ContactActivitiesProperty, data.Contacts.Activities);
        LoadProperty(FirstContactProperty, data.Contacts.First?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(LastContactProperty, data.Contacts.Last?.ToDateTime(TimeOnly.MinValue));
    }
}

/// <summary>Organizations or professional types to choose from.</summary>
public partial class ConnectionChoiceList : ReadOnlyListBase<ConnectionChoiceList, LookupInfo>
{
    public IReadOnlyList<(string Value, string Display)> Choices => [.. this.Select(x => (x.Id.ToString(), x.Name))];

    [FetchChild]
    private async Task FetchChild(IReadOnlyList<LookupData> rows, [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// One organization connection (PRO-1), added or changed by whoever may edit the person (checked
/// in SQL). Removing one entered by mistake is <see cref="DeletePersonOrganizationCommand"/>;
/// one that has ended gets an end date instead.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonOrganizationEdit : BusinessBase<PersonOrganizationEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }

    /// <summary>As a Guid string.</summary>
    [Display(Name = "Organization")]
    public partial string? OrganizationId { get; set; }

    [Display(Name = "Title")]
    [StringLength(200)]
    public partial string? Title { get; set; }

    /// <summary>As a Guid string; optional.</summary>
    [Display(Name = "Professional type")]
    public partial string? ProfessionalTypeId { get; set; }

    [Display(Name = "From")]
    public partial DateTime? FromOn { get; set; }

    [Display(Name = "To (leave empty while it continues)")]
    public partial DateTime? ToOn { get; set; }

    public partial long Version { get; private set; }

    /// <summary>The user may change the person's connections.</summary>
    public partial bool CanEdit { get; private set; }

    public partial ConnectionChoiceList Organizations { get; private set; }
    public partial ConnectionChoiceList Types { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new GuidChoiceRule(OrganizationIdProperty, required: true, "Choose an organization."));
        BusinessRules.AddRule(new GuidChoiceRule(ProfessionalTypeIdProperty, required: false, "Choose a professional type from the list."));
        BusinessRules.AddRule(new DateOrderRule(ToOnProperty, FromOnProperty));
        BusinessRules.AddRule(new Dependency(FromOnProperty, ToOnProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PersonOrganizationEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PersonOrganizationEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PersonOrganizationEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    [Create]
    private async Task Create(Guid personId, [Inject] IProfessionalDal dal, [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal)
    {
        // The person must exist and be editable; the save checks again in SQL.
        var person = await dal.GetForPersonAsync(personId);
        if (person is null || !person.CanEdit)
            throw new RecordNotFoundException("That person doesn't exist, or you can't change their record.");
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(CanEditProperty, true);
        LoadProperty(OrganizationIdProperty, null);
        LoadProperty(TitleProperty, null);
        LoadProperty(ProfessionalTypeIdProperty, null);
        await LoadChoicesAsync(dal, choicePortal, null);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IProfessionalDal dal, [Inject] IChildDataPortal<ConnectionChoiceList> choicePortal,
        [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetConnectionAsync(id) ?? throw new RecordNotFoundException("That connection doesn't exist, or you can't see it.");
        // Part of the person's record: in their access report.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [data.PersonId],
            Detail: "organization connection"));
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(OrganizationIdProperty, data.OrganizationId.ToString());
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(ProfessionalTypeIdProperty, data.ProfessionalTypeId?.ToString());
        LoadProperty(FromOnProperty, data.FromOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(ToOnProperty, data.ToOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(CanEditProperty, (await dal.GetForPersonAsync(data.PersonId))?.CanEdit == true);
        await LoadChoicesAsync(dal, choicePortal, id);
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    private async Task LoadChoicesAsync(IProfessionalDal dal, IChildDataPortal<ConnectionChoiceList> choicePortal, Guid? id)
    {
        var choices = await dal.GetChoicesAsync(id);
        LoadProperty(OrganizationsProperty, await choicePortal.FetchChildAsync(choices.Organizations));
        LoadProperty(TypesProperty, await choicePortal.FetchChildAsync(choices.Types));
    }

    [Insert]
    private async Task Insert([Inject] IProfessionalDal dal)
    {
        var (id, version) = await dal.InsertConnectionAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IProfessionalDal dal) => LoadProperty(VersionProperty, await dal.UpdateConnectionAsync(ToData()));

    private PersonOrganizationData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(PersonIdProperty),
        Guid.TryParse(ReadProperty(OrganizationIdProperty), out var organization) ? organization : Guid.Empty,
        string.Empty, string.Empty,
        string.IsNullOrWhiteSpace(ReadProperty(TitleProperty)) ? null : ReadProperty(TitleProperty)!.Trim(),
        Guid.TryParse(ReadProperty(ProfessionalTypeIdProperty), out var type) ? type : null, null,
        ReadProperty(FromOnProperty) is { } from ? DateOnly.FromDateTime(from) : null,
        ReadProperty(ToOnProperty) is { } to ? DateOnly.FromDateTime(to) : null,
        ReadProperty(VersionProperty));

    /// <summary>A Guid-string choice: a Guid, or empty when not required.</summary>
    internal sealed class GuidChoiceRule : BusinessRule
    {
        private readonly bool _required;
        private readonly string _message;

        public GuidChoiceRule(Csla.Core.IPropertyInfo primary, bool required, string message)
            : base(primary)
        {
            _required = required;
            _message = message;
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            var value = context.InputPropertyValues[PrimaryProperty!] as string;
            if (string.IsNullOrWhiteSpace(value) ? _required : !Guid.TryParse(value, out _))
                context.AddErrorResult(_message);
        }
    }

    private sealed class DateOrderRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _from;

        public DateOrderRule(Csla.Core.IPropertyInfo to, Csla.Core.IPropertyInfo from)
            : base(to)
        {
            _from = from;
            InputProperties.Add(to);
            InputProperties.Add(from);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is DateTime to && context.InputPropertyValues[_from] is DateTime from && to < from)
                context.AddErrorResult("The end date can't be before the start date.");
        }
    }
}

/// <summary>Removes a connection entered by mistake; its work contact details stay as personal ones.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class DeletePersonOrganizationCommand : CommandBase<DeletePersonOrganizationCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(DeletePersonOrganizationCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));

    [Execute]
    private async Task Execute(Guid connectionId, [Inject] IProfessionalDal dal)
    {
        await dal.DeleteConnectionAsync(connectionId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>Adds, changes or removes a general note on a professional (PRO-6).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ProfessionalNoteCommand : CommandBase<ProfessionalNoteCommand>
{
    public const string Add = "add";
    public const string Change = "change";
    public const string Remove = "remove";

    /// <summary>The note added or changed.</summary>
    public partial Guid NoteId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ProfessionalNoteCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));

    /// <param name="id">The person for <see cref="Add"/>; the note otherwise.</param>
    [Execute]
    private async Task Execute(string action, Guid id, string text, [Inject] IProfessionalDal dal)
    {
        switch (action)
        {
            case Add:
                LoadProperty(NoteIdProperty, await dal.AddNoteAsync(id, text));
                break;
            case Change:
                await dal.UpdateNoteAsync(id, text);
                LoadProperty(NoteIdProperty, id);
                break;
            case Remove:
                await dal.DeleteNoteAsync(id);
                LoadProperty(NoteIdProperty, id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }
}

/// <summary>A work contact detail in the directory (PRO-5).</summary>
[CslaImplementProperties]
public partial class WorkContactInfo : ReadOnlyBase<WorkContactInfo>
{
    public partial Guid PersonOrganizationId { get; private set; }
    public partial string Kind { get; private set; }
    public partial string Value { get; private set; }

    [FetchChild]
    private void FetchChild(WorkContactData data)
    {
        LoadProperty(PersonOrganizationIdProperty, data.PersonOrganizationId);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ValueProperty, data.Value);
    }
}

public partial class WorkContactList : ReadOnlyListBase<WorkContactList, WorkContactInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<WorkContactData> rows, [Inject] IChildDataPortal<WorkContactInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A professional in the directory (PRO-5): only their name, connections, work contacts and notes.</summary>
[CslaImplementProperties]
public partial class DirectoryEntryInfo : ReadOnlyBase<DirectoryEntryInfo>
{
    public partial Guid PersonId { get; private set; }
    public partial string Name { get; private set; }
    public partial PersonOrganizationList Connections { get; private set; }
    public partial WorkContactList WorkContacts { get; private set; }
    public partial ProfessionalNoteList Notes { get; private set; }

    /// <summary>PER-8: the person's whereabouts and contact details aren't shared.</summary>
    public partial bool DoNotDisclose { get; private set; }

    /// <summary>No current connection: shown as a past professional.</summary>
    public bool IsPast => !Connections.Any(c => c.IsCurrent);

    [FetchChild]
    private async Task FetchChild(DirectoryEntryData data,
        [Inject] IChildDataPortal<PersonOrganizationList> connectionPortal,
        [Inject] IChildDataPortal<WorkContactList> contactPortal,
        [Inject] IChildDataPortal<ProfessionalNoteList> notePortal)
    {
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(ConnectionsProperty, await connectionPortal.FetchChildAsync(data.Connections));
        LoadProperty(WorkContactsProperty, await contactPortal.FetchChildAsync(data.WorkContacts));
        LoadProperty(NotesProperty, await notePortal.FetchChildAsync(data.Notes));
        LoadProperty(DoNotDiscloseProperty, data.DoNotDisclose);
    }
}

/// <summary>
/// The professional directory (PRO-5): case workers, the intake team and Directors see every
/// professional; reporters can't. Each search is in the access log, with the people it showed.
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class ProfessionalDirectory : ReadOnlyListBase<ProfessionalDirectory, DirectoryEntryInfo>
{
    public const int Limit = 100;

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ProfessionalDirectory), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(string query, [Inject] IProfessionalDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<DirectoryEntryInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.SearchDirectoryAsync(query?.Trim() ?? string.Empty, Limit);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // The search text goes only to the protected access log (SEC-8).
        await audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.Search, RecordType: "person", RecordIds: [.. rows.Select(r => r.PersonId)],
            Detail: "professional directory: " + (query?.Trim() ?? string.Empty)));
        await session.CommitAsync();
    }
}
