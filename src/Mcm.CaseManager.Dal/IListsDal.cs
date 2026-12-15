namespace Mcm.CaseManager.Dal;

/// <summary>
/// The Administrator's lookup lists (ADM-1). Each list is a table with a name, an optional
/// definition, a sort order and a retired flag; values are retired, never deleted (CASE-17).
/// Changes need the Administrator role, checked in SQL.
/// </summary>
public interface ILookupAdminDal
{
    Task<IReadOnlyList<LookupItemData>> ListAsync(string list, CancellationToken ct = default);

    Task<LookupItemData?> GetAsync(string list, Guid id, CancellationToken ct = default);

    Task<(Guid Id, long Version)> InsertAsync(string list, LookupItemData item, CancellationToken ct = default);

    Task<long> UpdateAsync(string list, LookupItemData item, CancellationToken ct = default);

    /// <summary>Entries of the same list whose names look like <paramref name="name"/> (ADM-4).</summary>
    Task<IReadOnlyList<NameWarningData>> CheckNameAsync(string list, Guid? id, string name, CancellationToken ct = default);

    /// <summary>Pairs of entries in a list that look redundant (ADM-4).</summary>
    Task<IReadOnlyList<DuplicateData>> ListDuplicatesAsync(string list, CancellationToken ct = default);
}

/// <summary>The lists <see cref="ILookupAdminDal"/> edits, by their stored names.</summary>
public static class LookupLists
{
    public const string Languages = "language";
    public const string InquiryTypes = "inquiry_type";
    public const string ActivityTypes = "activity_type";
    public const string CaseCategories = "case_category";
    public const string AffiliationTypes = "affiliation_type";
    public const string Skills = "skill";
    public const string TrainingTypes = "training_type";
    public const string ScreeningTypes = "screening_type";
    public const string IncidentTypes = "incident_type";
    public const string MilestoneTypes = "milestone_type";
    public const string ConsentServices = "consent_service";
    public const string PublicityTypes = "publicity_type";
    public const string ProfessionalTypes = "professional_type";
    public const string TimeTypes = "time_type";
    public const string CaseTaskTemplates = "case_task_template";

    public static readonly IReadOnlyList<string> All =
        [InquiryTypes, ActivityTypes, CaseCategories, ConsentServices, PublicityTypes, ProfessionalTypes, Languages, AffiliationTypes, Skills, TrainingTypes, ScreeningTypes, IncidentTypes, MilestoneTypes, TimeTypes, CaseTaskTemplates];

    /// <summary>Lists whose entries can name the service that needs signed consent (CASE-27).</summary>
    public static bool HasConsentService(string list) => list is ActivityTypes or PublicityTypes;

    /// <summary>Lists whose entries carry a standard validity period (TEAM-13, TEAM-19).</summary>
    public static bool HasValidity(string list) => list is TrainingTypes or ScreeningTypes;

    /// <summary>Lists whose entries carry a definition shown to users (CASE-22).</summary>
    public static bool HasDefinition(string list) => list != Languages;

    /// <summary>Lists whose entries are task templates: when, how soon and how urgent (CASE-10).</summary>
    public static bool HasTaskFields(string list) => list == CaseTaskTemplates;

    public static string Check(string list)
        => All.Contains(list) ? list : throw new ArgumentException("There is no such list.", nameof(list));
}

/// <param name="TrainingKind">For trainings only: training or certification (TEAM-13).</param>
/// <param name="ValidityMonths">For trainings and screenings: the standard validity period, if any (TEAM-13, TEAM-19).</param>
/// <param name="Required">For screenings only: every team member is expected to have it (TEAM-20).</param>
/// <param name="IsTeam">For positions only: whether holding it puts a person in the team directory and protects their client history (TEAM-8).</param>
/// <param name="ConsentServiceId">For activity and publicity types: the service needing signed consent it belongs to, if any (CASE-27).</param>
/// <param name="TaskEvent">For task templates only: opened, closed or reopened (CASE-10).</param>
/// <param name="DueDays">For task templates only: days from the change to the due date, if any.</param>
/// <param name="TaskPriority">For task templates only: high, normal or low.</param>
public sealed record LookupItemData(
    Guid Id, string Name, string? Definition, int SortOrder, bool Retired, string? Code, long Version, bool IsTeam = false,
    string? TrainingKind = null, int? ValidityMonths = null, bool Required = false, Guid? ConsentServiceId = null,
    string? TaskEvent = null, int? DueDays = null, string? TaskPriority = null);

/// <summary>Something that looks like the name being entered (ADM-4).</summary>
/// <param name="Kind">same_name, similar_name, retired, parent, child, name_is_keyword or keyword_is_name.</param>
public sealed record NameWarningData(string Kind, Guid Id, string Path, bool Retired);

/// <summary>Two entries that look redundant (ADM-4).</summary>
public sealed record DuplicateData(string Kind, Guid FirstId, string FirstPath, Guid SecondId, string SecondPath);

/// <summary>The tag list (CASE-17, CASE-22, CASE-24, CASE-25). Reading needs a record role; changes need the Administrator.</summary>
public interface ITagDal
{
    /// <summary>The tags directly under <paramref name="parentId"/> (top level when null).</summary>
    Task<IReadOnlyList<TagData>> ListChildrenAsync(Guid? parentId, bool includeRetired, CancellationToken ct = default);

    /// <summary>Active tags whose name or keywords match <paramref name="text"/>, best first.</summary>
    Task<IReadOnlyList<TagData>> SearchAsync(string text, int limit, CancellationToken ct = default);

    /// <summary>Every tag, in tree order.</summary>
    Task<IReadOnlyList<TagData>> ListAllAsync(bool includeRetired, CancellationToken ct = default);

    /// <summary>The given tags, for showing chips.</summary>
    Task<IReadOnlyList<TagData>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    Task<TagData?> GetAsync(Guid id, CancellationToken ct = default);

    Task<(Guid Id, long Version)> InsertAsync(TagData tag, CancellationToken ct = default);

    Task<long> UpdateAsync(TagData tag, CancellationToken ct = default);

    Task<IReadOnlyList<NameWarningData>> CheckAsync(Guid? id, Guid? parentId, string name, IReadOnlyList<string> keywords, CancellationToken ct = default);

    Task<IReadOnlyList<DuplicateData>> ListDuplicatesAsync(CancellationToken ct = default);
}

public sealed record TagData(
    Guid Id, Guid? ParentId, string Name, string? Definition, IReadOnlyList<string> Keywords, int SortOrder, bool Retired,
    string Path, int Depth, int ChildCount, long Version);
