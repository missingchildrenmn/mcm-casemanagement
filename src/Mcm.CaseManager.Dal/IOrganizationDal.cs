namespace Mcm.CaseManager.Dal;

/// <summary>
/// Organizations (REF-3): agencies, police departments, news outlets and so on. Anyone with a
/// record role reads them (they hold no client data); changes need the Administrator, checked in
/// SQL. Retired, never deleted.
/// </summary>
public interface IOrganizationDal
{
    /// <summary>Organizations by name; retired ones only when asked.</summary>
    Task<IReadOnlyList<OrganizationData>> ListAsync(bool includeRetired, CancellationToken ct = default);

    Task<OrganizationData?> GetAsync(Guid id, CancellationToken ct = default);

    Task<(Guid Id, long Version)> InsertAsync(OrganizationData organization, CancellationToken ct = default);

    Task<long> UpdateAsync(OrganizationData organization, CancellationToken ct = default);
}

/// <summary>The kinds of organization (data-model.md "organization").</summary>
public static class OrganizationKinds
{
    public static readonly IReadOnlyList<(string Value, string Label)> All =
    [
        ("law_enforcement", "Law enforcement agency"),
        ("county_cps", "County CPS"),
        ("social_services", "Social services"),
        ("law_firm", "Law firm"),
        ("legal_aid", "Legal aid organization"),
        ("news_outlet", "News outlet"),
        ("advocacy", "Advocacy organization"),
        ("partner_nonprofit", "Partner nonprofit"),
        ("school", "School"),
        ("other", "Other"),
    ];

    public static bool IsValid(string? kind) => All.Any(k => k.Value == kind);

    public static string DisplayName(string kind) => All.FirstOrDefault(k => k.Value == kind).Label ?? kind;
}

public sealed record OrganizationData(
    Guid Id,
    string Name,
    string Kind,
    string? Phone,
    string? Email,
    string? Address,
    string? Website,
    string? Notes,
    bool Retired,
    long Version);
