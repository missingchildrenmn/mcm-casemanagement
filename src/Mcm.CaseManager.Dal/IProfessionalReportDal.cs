namespace Mcm.CaseManager.Dal;

/// <summary>
/// The professional contact report (PRO-3), for Directors. It names people and lists case
/// numbers, so it is not a de-identified report; it counts only what the Director may see.
/// </summary>
public interface IProfessionalReportDal
{
    /// <summary>The report, or null unless the user is a Director.</summary>
    Task<ProfessionalReportData?> GetAsync(ProfessionalReportCriteria criteria, CancellationToken ct = default);
}

/// <param name="From">The first day counted (MCM's date).</param>
/// <param name="To">The last day counted.</param>
/// <param name="ProfessionalTypeId">Only professionals with a connection of this type, and only their contacts in the organizations' lines.</param>
/// <param name="OrganizationKind">Only organizations of this kind, and professionals connected to one.</param>
/// <param name="OrganizationId">Only this organization, and professionals connected to it.</param>
public sealed record ProfessionalReportCriteria(DateOnly From, DateOnly To, Guid? ProfessionalTypeId, string? OrganizationKind, Guid? OrganizationId);

public static class ProfessionalReportRowKinds
{
    public const string Professional = "professional";
    public const string Organization = "organization";
    public const string ProfessionalType = "professional_type";
    public const string OrganizationKind = "organization_kind";
}

/// <summary>One line of the report: a professional, an organization, or a total by type or kind.</summary>
/// <param name="Id">The person or organization; null on a total.</param>
/// <param name="Name">The person's or organization's name, the type's name, or the kind code.</param>
/// <param name="Detail">A professional's connections ("organization (type)"); an organization's kind code; null on a total.</param>
/// <param name="Members">On a total: how many professionals or organizations it adds up.</param>
/// <param name="Contacts">Cases taken part in, referrals and activities (PRO-2).</param>
/// <param name="Cases">Distinct cases the contacts are on.</param>
/// <param name="CaseNumbers">Those cases' numbers, comma-separated; null on a total.</param>
/// <param name="OrganizationIds">The organization, or those a professional's connections name.</param>
public sealed record ProfessionalReportRow(
    string Kind,
    Guid? Id,
    string Name,
    string? Detail,
    int Members,
    int Contacts,
    int Cases,
    DateOnly? First,
    DateOnly? Last,
    string? CaseNumbers,
    IReadOnlyList<Guid> CaseIds,
    IReadOnlyList<Guid> OrganizationIds);

/// <param name="Types">Every professional type, retired ones marked, for the filter.</param>
/// <param name="Organizations">Every organization, retired ones marked, for the filter.</param>
public sealed record ProfessionalReportData(IReadOnlyList<ProfessionalReportRow> Rows, IReadOnlyList<LookupData> Types, IReadOnlyList<LookupData> Organizations);
