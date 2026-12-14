using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>
/// A tag (CASE-17, CASE-22, CASE-25): a name, an optional parent (at most three levels, checked
/// in the database), a definition shown when it's picked, search keywords, and a retired flag.
/// Only the Administrator edits tags.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TagEdit : BusinessBase<TagEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Under")]
    public partial Guid? ParentId { get; set; }

    [Display(Name = "Name")]
    [StringLength(80)]
    public partial string Name { get; set; }

    [Display(Name = "Definition")]
    [StringLength(1000)]
    public partial string? Definition { get; set; }

    /// <summary>Search keywords, comma-separated (CASE-25).</summary>
    [Display(Name = "Search keywords")]
    [StringLength(1000)]
    public partial string? Keywords { get; set; }

    [Display(Name = "Order among its siblings")]
    public partial int SortOrder { get; set; }

    [Display(Name = "Retired (no longer offered)")]
    public partial bool Retired { get; set; }

    public partial string? Path { get; private set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(NameProperty) { MessageText = "A name is needed." });
        BusinessRules.AddRule(new MinValue<int>(SortOrderProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new KeywordsRule(KeywordsProperty));
        BusinessRules.AddRule(new RegExMatch(NameProperty, "^[^›]*$") { MessageText = "A tag name can't contain ›, which separates the levels of a path." });
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TagEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(TagEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(TagEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    /// <summary>A new tag under <paramref name="parentId"/> (<see cref="Guid.Empty"/> for the top level).</summary>
    [Create]
    private async Task Create(Guid parentId)
    {
        LoadProperty(ParentIdProperty, NameWarningList.NullIfEmpty(parentId));
        LoadProperty(SortOrderProperty, 100);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] ITagDal dal)
    {
        var data = await dal.GetAsync(id) ?? throw new RecordNotFoundException("That tag doesn't exist.");
        LoadProperty(IdProperty, data.Id);
        LoadProperty(ParentIdProperty, data.ParentId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(KeywordsProperty, TagText.JoinKeywords(data.Keywords));
        LoadProperty(SortOrderProperty, data.SortOrder);
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(PathProperty, data.Path);
        LoadProperty(VersionProperty, data.Version);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ITagDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
        LoadProperty(PathProperty, (await dal.GetAsync(id))?.Path);
    }

    [Update]
    private async Task Update([Inject] ITagDal dal)
    {
        LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));
        // A rename or move changes the path.
        LoadProperty(PathProperty, (await dal.GetAsync(ReadProperty(IdProperty)))?.Path);
    }

    private TagData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(ParentIdProperty), ReadProperty(NameProperty).Trim(),
        ListText.Clean(ReadProperty(DefinitionProperty)), TagText.SplitKeywords(ReadProperty(KeywordsProperty)),
        ReadProperty(SortOrderProperty), ReadProperty(RetiredProperty), string.Empty, 0, 0, ReadProperty(VersionProperty));

    /// <summary>Each keyword is short; a long one is usually a sentence typed in the wrong box.</summary>
    private sealed class KeywordsRule : BusinessRule
    {
        public KeywordsRule(Csla.Core.IPropertyInfo property)
            : base(property) => InputProperties.Add(property);

        protected override void Execute(IRuleContext context)
        {
            var value = (string?)context.InputPropertyValues[PrimaryProperty!];
            if (TagText.SplitKeywords(value).Any(k => k.Length > 40))
                context.AddErrorResult("Keep each keyword short, and separate them with commas.");
        }
    }
}

/// <summary>One tag, with its path, for the picker and the Administrator's screens.</summary>
[CslaImplementProperties]
public partial class TagInfo : ReadOnlyBase<TagInfo>
{
    public partial Guid Id { get; private set; }
    public partial Guid? ParentId { get; private set; }
    public partial string Name { get; private set; }
    public partial string? Definition { get; private set; }
    public partial string Keywords { get; private set; }
    public partial bool Retired { get; private set; }

    /// <summary>"Vulnerable › Medical › ADHD".</summary>
    public partial string Path { get; private set; }

    /// <summary>1 for a top-level tag.</summary>
    public partial int Depth { get; private set; }

    /// <summary>Active sub-tags.</summary>
    public partial int ChildCount { get; private set; }

    /// <summary>The path without the last level: where the tag sits.</summary>
    public string? ParentPath => Depth > 1 ? Path[..Path.LastIndexOf(" › ", StringComparison.Ordinal)] : null;

    [FetchChild]
    private void FetchChild(TagData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(ParentIdProperty, data.ParentId);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(KeywordsProperty, TagText.JoinKeywords(data.Keywords));
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(PathProperty, data.Path);
        LoadProperty(DepthProperty, data.Depth);
        LoadProperty(ChildCountProperty, data.ChildCount);
    }
}

/// <summary>Which tags a <see cref="TagList"/> holds.</summary>
public enum TagQuery
{
    /// <summary>The tags directly under a parent (value: the parent id, or empty for the top level).</summary>
    Children,

    /// <summary>Active tags matching the typed text by name or keyword (value: the text).</summary>
    Search,

    /// <summary>Every tag, in tree order (value unused).</summary>
    All,

    /// <summary>Given tags (value: ids, comma-separated), for showing chips.</summary>
    Selected,
}

/// <summary>
/// Tags for the picker (CASE-24) and the Administrator's screens. Anyone who works with records
/// may read them. A search is access-logged, like every search (AUD-2).
/// </summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class TagList : ReadOnlyListBase<TagList, TagInfo>
{
    public const int SearchLimit = 12;

    private static readonly string[] ReaderRoles = [.. McmRoles.RecordRoles, McmRoles.Administrator];

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(TagList),
            new IsInRole(AuthorizationActions.GetObject, ReaderRoles));

    public TagInfo? Find(Guid id) => this.FirstOrDefault(t => t.Id == id);

    [Fetch]
    private async Task Fetch(TagQuery query, string value, bool includeRetired, [Inject] ITagDal dal,
        [Inject] IAuditDal audit, [Inject] IChildDataPortal<TagInfo> childPortal)
    {
        var rows = query switch
        {
            TagQuery.Children => await dal.ListChildrenAsync(Guid.TryParse(value, out var parent) ? parent : null, includeRetired),
            TagQuery.Search => await dal.SearchAsync(value ?? string.Empty, SearchLimit),
            TagQuery.All => await dal.ListAllAsync(includeRetired),
            TagQuery.Selected => await dal.GetManyAsync(TagText.ParseIds(value)),
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        if (query == TagQuery.Search)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.Search, RecordType: "tag",
                RecordIds: [.. rows.Select(r => r.Id)], Detail: "tag search"));
    }
}

public static class TagText
{
    public static IReadOnlyList<string> SplitKeywords(string? value)
        => [.. (value ?? string.Empty).Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    public static string JoinKeywords(IEnumerable<string> keywords) => string.Join(", ", keywords);

    public static string JoinIds(IEnumerable<Guid> ids) => string.Join(',', ids);

    public static IReadOnlyCollection<Guid> ParseIds(string? value)
        => [.. (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => Guid.TryParse(v, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct()];
}
