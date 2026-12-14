using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// The Directors' own material on a PEP's file: notes with documents (PEP-12) and the summary
// (PEP-13). Each is Directors only (the default) or shared with the file's readers (PEP-14).
// Directors write and correct it; every edit is in the change log. Checked in SQL.

/// <summary>A note on the file, as the file lists it.</summary>
[CslaImplementProperties]
public partial class PepNoteInfo : ReadOnlyBase<PepNoteInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Title { get; private set; }
    public partial string? Body { get; private set; }
    public partial string Visibility { get; private set; }
    public partial string? WrittenBy { get; private set; }
    public partial DateTime WrittenAt { get; private set; }
    public partial int FileCount { get; private set; }

    [FetchChild]
    private void FetchChild(PepNoteData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(BodyProperty, data.Body);
        LoadProperty(VisibilityProperty, data.Visibility);
        LoadProperty(WrittenByProperty, data.WrittenByName);
        LoadProperty(WrittenAtProperty, data.WrittenAt.UtcDateTime);
        LoadProperty(FileCountProperty, data.FileCount);
    }
}

/// <summary>The notes on a person's file that the user may see (PEP-12, PEP-14).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepNoteList : ReadOnlyListBase<PepNoteList, PepNoteInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepNoteList), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPepNoteDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepNoteInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = await dal.ListAsync(personId);
        if (rows is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "pep notes"));
            await session.CommitAsync();
            throw new RecordNotFoundException("There is no file for this person that you can see.");
        }
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // PEP-9: logged against the notes and the person, so it shows in their access report.
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "pep_note",
                RecordIds: [.. rows.Select(r => r.Id), personId], Detail: "pep file"));
        await session.CommitAsync();
    }

    /// <summary>Rows already read and logged by the parent (the printable file, PEP-15).</summary>
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepNoteData> rows, [Inject] IChildDataPortal<PepNoteInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Writes or corrects a note on the file (PEP-12). Directors only.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepNoteEdit : BusinessBase<PepNoteEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }

    [Display(Name = "Title")]
    [StringLength(200)]
    public partial string? Title { get; set; }

    [Display(Name = "Note")]
    [StringLength(8000)]
    public partial string? Body { get; set; }

    [Display(Name = "Who sees it")]
    public partial string? Visibility { get; set; }

    public partial string? WrittenBy { get; private set; }
    public partial DateTime? WrittenAt { get; private set; }
    public partial int FileCount { get; private set; }
    public partial bool CanChange { get; private set; }
    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(TitleProperty) { MessageText = "Give the note a title." });
        BusinessRules.AddRule(new Required(VisibilityProperty) { MessageText = "Choose who sees it." });
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PepNoteEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director));
        BusinessRules.AddRule(typeof(PepNoteEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PepNoteEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Create]
    private async Task Create(Guid personId, [Inject] IPepNoteDal dal)
    {
        if (!await dal.CanAddAsync(personId))
            throw new RecordNotFoundException("There is no file for this person that you can add to.");
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(PersonNameProperty, string.Empty);
        LoadProperty(TitleProperty, null);
        LoadProperty(BodyProperty, null);
        // PEP-14: the Directors' notes and documents are for the Directors unless they share them.
        LoadProperty(VisibilityProperty, PepNoteValues.DirectorsOnly);
        LoadProperty(WrittenByProperty, null);
        LoadProperty(WrittenAtProperty, null);
        LoadProperty(CanChangeProperty, true);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid noteId, [Inject] IPepNoteDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(noteId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "pep_note", RecordIds: [noteId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That note doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(BodyProperty, data.Body);
        LoadProperty(VisibilityProperty, data.Visibility);
        LoadProperty(WrittenByProperty, data.WrittenByName);
        LoadProperty(WrittenAtProperty, data.WrittenAt.UtcDateTime);
        LoadProperty(FileCountProperty, data.FileCount);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        // PEP-9: logged against the note and the person.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "pep_note", RecordIds: [data.Id, data.PersonId]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IPepNoteDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IPepNoteDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    private PepNoteUpdate ToUpdate() => new(
        ReadProperty(IdProperty), ReadProperty(PersonIdProperty), ReadProperty(TitleProperty) ?? string.Empty,
        ReadProperty(BodyProperty), ReadProperty(VisibilityProperty) ?? PepNoteValues.DirectorsOnly, ReadProperty(VersionProperty));
}

/// <summary>
/// The summary at the top of the file (PEP-13): read by whoever may see it, written by the file's
/// Directors. A file with no summary yet fetches an empty one, which its first save inserts.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepSummaryEdit : BusinessBase<PepSummaryEdit>
{
    public partial Guid PersonId { get; private set; }

    [Display(Name = "Summary")]
    [StringLength(10000)]
    public partial string? Summary { get; set; }

    [Display(Name = "Who sees it")]
    public partial string? Visibility { get; set; }

    public partial bool CanChange { get; private set; }

    /// <summary>0 while the file has no summary.</summary>
    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(VisibilityProperty) { MessageText = "Choose who sees it." });
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(PepSummaryEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(PepSummaryEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IPepNoteDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetSummaryAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "pep summary"));
            await session.CommitAsync();
            throw new RecordNotFoundException("There is no file for this person that you can see.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(SummaryProperty, data.Summary);
        LoadProperty(VisibilityProperty, data.Visibility);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        // PEP-9: a summary the user read is logged against the person.
        if (data.Summary is not null)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "pep_summary", RecordIds: [personId]));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IPepNoteDal dal)
        => LoadProperty(VersionProperty, await dal.SaveSummaryAsync(ReadProperty(PersonIdProperty), ReadProperty(SummaryProperty) ?? string.Empty,
            ReadProperty(VisibilityProperty) ?? PepNoteValues.DirectorsOnly, ReadProperty(VersionProperty)));
}
