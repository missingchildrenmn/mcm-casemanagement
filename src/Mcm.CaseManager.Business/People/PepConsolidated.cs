using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// The Directors' consolidated file of a PEP (PEP-11) and its highlights (PEP-13): everything MCM
// knows about the person, drawn from every case and inquiry, for the Directors only (PEP-14).
// Checked in SQL.

/// <summary>Something on the consolidated file, drawn from a case or inquiry.</summary>
[CslaImplementProperties]
public partial class PepItemInfo : ReadOnlyBase<PepItemInfo>
{
    public partial string Kind { get; private set; }
    public partial Guid Id { get; private set; }
    public partial DateTime? At { get; private set; }
    public partial Guid? CaseId { get; private set; }
    public partial string? CaseNumber { get; private set; }
    public partial Guid? InquiryId { get; private set; }
    public partial string? InquiryNumber { get; private set; }
    public partial string Title { get; private set; }
    public partial string? Detail { get; private set; }

    /// <summary>A finding whose match isn't confirmed (BGC-2).</summary>
    public partial bool Unconfirmed { get; private set; }

    public partial Guid? HighlightId { get; private set; }
    public partial string? HighlightComment { get; private set; }

    public bool IsHighlight => HighlightId is not null;

    [FetchChild]
    private void FetchChild(PepItemData data)
    {
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(AtProperty, data.At?.UtcDateTime);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(CaseNumberProperty, data.CaseNumber);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(InquiryNumberProperty, data.InquiryNumber);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(DetailProperty, data.Detail);
        LoadProperty(UnconfirmedProperty, data.Unconfirmed);
        LoadProperty(HighlightIdProperty, data.HighlightId);
        LoadProperty(HighlightCommentProperty, data.HighlightComment);
    }
}

public partial class PepItemList : ReadOnlyListBase<PepItemList, PepItemInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepItemData> rows, [Inject] IChildDataPortal<PepItemInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A name, alias, contact detail or vehicle on the consolidated file.</summary>
[CslaImplementProperties]
public partial class PepIdentityInfo : ReadOnlyBase<PepIdentityInfo>
{
    /// <summary>name, contact or vehicle.</summary>
    public partial string Section { get; private set; }

    public partial string Kind { get; private set; }
    public partial string Value { get; private set; }
    public partial string? Note { get; private set; }

    [FetchChild]
    private void FetchChild(PepIdentityData data)
    {
        LoadProperty(SectionProperty, data.Section);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(ValueProperty, data.Value);
        LoadProperty(NoteProperty, data.Note);
    }
}

public partial class PepIdentityList : ReadOnlyListBase<PepIdentityList, PepIdentityInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepIdentityData> rows, [Inject] IChildDataPortal<PepIdentityInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A highlight whose item is no longer on the file, so a Director can remove it.</summary>
[CslaImplementProperties]
public partial class PepLostHighlightInfo : ReadOnlyBase<PepLostHighlightInfo>
{
    public partial Guid HighlightId { get; private set; }
    public partial string Kind { get; private set; }
    public partial string? Comment { get; private set; }
    public partial DateTime MarkedAt { get; private set; }

    [FetchChild]
    private void FetchChild(PepLostHighlightData data)
    {
        LoadProperty(HighlightIdProperty, data.HighlightId);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(CommentProperty, data.Comment);
        LoadProperty(MarkedAtProperty, data.MarkedAt.UtcDateTime);
    }
}

public partial class PepLostHighlightList : ReadOnlyListBase<PepLostHighlightList, PepLostHighlightInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<PepLostHighlightData> rows, [Inject] IChildDataPortal<PepLostHighlightInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>The Directors' consolidated file of a PEP (PEP-11). Every view is logged (PEP-9).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepConsolidatedFile : ReadOnlyBase<PepConsolidatedFile>
{
    public partial Guid PersonId { get; private set; }
    public partial string Name { get; private set; }
    public partial DateTime? BirthDate { get; private set; }
    public partial int? BirthYear { get; private set; }
    public partial PepItemList Items { get; private set; }
    public partial PepIdentityList Identity { get; private set; }
    public partial PepLostHighlightList LostHighlights { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepConsolidatedFile), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    [Fetch]
    private Task Fetch(Guid personId, [Inject] IPepConsolidatedDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<PepItemList> itemsPortal, [Inject] IChildDataPortal<PepIdentityList> identityPortal,
        [Inject] IChildDataPortal<PepLostHighlightList> lostPortal)
        => LoadAsync(personId, null, [], dal, audit, sessions, itemsPortal, identityPortal, lostPortal);

    /// <summary>
    /// PEP-15: the file for printing, with the sections chosen (<see cref="PepPrintSections"/>);
    /// logged as an export (AUD-2), and like every export of identifiable data it needs the
    /// Export permission (ADM-3).
    /// </summary>
    [Fetch]
    private async Task Fetch(Guid personId, string printSections, [Inject] IPepConsolidatedDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] ApplicationContext applicationContext,
        [Inject] IPepRecordDal recordDal, [Inject] IPepNoteDal noteDal,
        [Inject] IChildDataPortal<PepItemList> itemsPortal, [Inject] IChildDataPortal<PepIdentityList> identityPortal,
        [Inject] IChildDataPortal<PepLostHighlightList> lostPortal)
    {
        if (!McmPermissions.Has(applicationContext.Principal, McmPermissions.Export))
        {
            // A refused export is recorded too.
            await using (var denied = await sessions.BeginAsync())
            {
                await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId],
                    Detail: "pep consolidated print"));
                await denied.CommitAsync();
            }
            throw new Csla.Security.SecurityException("Printing the file needs the Export permission.");
        }
        var sections = PepPrintSections.Parse(printSections);
        if (sections.Count == 0)
            throw new ChangeRefusedException("Choose at least one section to print.");
        // The outside records and notes the printout will show, named in the export entry too.
        List<Guid> extra = [];
        if (sections.Contains(PepPrintSections.Records))
            extra.AddRange((await recordDal.ListAsync(personId) ?? []).Select(r => r.Id));
        if (sections.Contains(PepPrintSections.Notes))
            extra.AddRange((await noteDal.ListAsync(personId) ?? []).Select(n => n.Id));
        await LoadAsync(personId, sections, extra, dal, audit, sessions, itemsPortal, identityPortal, lostPortal);
    }

    private async Task LoadAsync(Guid personId, IReadOnlyList<string>? printSections, IReadOnlyList<Guid> printedRecords, IPepConsolidatedDal dal, IAuditDal audit,
        IDalSessionFactory sessions, IChildDataPortal<PepItemList> itemsPortal, IChildDataPortal<PepIdentityList> identityPortal,
        IChildDataPortal<PepLostHighlightList> lostPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "pep consolidated file"));
            await session.CommitAsync();
            throw new RecordNotFoundException("There is no file for this person that you can see.");
        }
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(BirthDateProperty, data.BirthDate?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(BirthYearProperty, data.BirthYear);
        LoadProperty(ItemsProperty, await itemsPortal.FetchChildAsync(data.Items));
        LoadProperty(IdentityProperty, await identityPortal.FetchChildAsync(data.Identity));
        LoadProperty(LostHighlightsProperty, await lostPortal.FetchChildAsync(data.LostHighlights));
        // PEP-9, AUD-9: logged against the person, every item and every case and inquiry it draws
        // from, so the view shows in each of their access reports. A print is an export, naming
        // the sections printed (the items logged are those the sections can show).
        var items = printSections is null ? data.Items : data.Items.Where(i => PepPrintSections.Shows(printSections, i)).ToList();
        await audit.WriteAccessAsync(new AccessLogEntry(printSections is null ? AccessAction.View : AccessAction.Export, RecordType: "pep_file",
            RecordIds: [data.PersonId, .. items.Select(i => i.Id),
                .. items.Where(i => i.CaseId is not null).Select(i => i.CaseId!.Value),
                .. items.Where(i => i.InquiryId is not null).Select(i => i.InquiryId!.Value),
                .. printSections is null ? data.LostHighlights.Select(l => l.HighlightId) : printedRecords],
            Detail: printSections is null ? "consolidated" : "consolidated print: " + string.Join(",", printSections)));
        await session.CommitAsync();
    }
}

/// <summary>Marks an item on the consolidated file as a highlight, or removes one (PEP-13). Directors only.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PepHighlightCommand : CommandBase<PepHighlightCommand>
{
    public partial Guid? HighlightId { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PepHighlightCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));

    /// <summary>Marks the item, or changes its comment.</summary>
    [Execute]
    private async Task Execute(Guid personId, string itemKind, Guid itemId, string? comment, [Inject] IPepConsolidatedDal dal)
        => LoadProperty(HighlightIdProperty, await dal.MarkAsync(personId, itemKind, itemId, comment));

    /// <summary>Removes the highlight.</summary>
    [Execute]
    private async Task Execute(Guid personId, Guid highlightId, [Inject] IPepConsolidatedDal dal)
    {
        await dal.UnmarkAsync(personId, highlightId);
        LoadProperty(HighlightIdProperty, null);
    }
}
