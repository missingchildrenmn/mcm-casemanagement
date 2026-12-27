namespace Mcm.CaseManager.Dal;

/// <summary>
/// Vehicles recorded on a person (LINK-1). They are client data: read with
/// <c>mcm.can_see_client_data</c> and changed with <c>mcm.can_edit_person</c>.
/// </summary>
public interface IVehicleDal
{
    /// <summary>The person's vehicles; null when the user can't see the person's client data.</summary>
    Task<PersonVehiclesData?> ListAsync(Guid personId, CancellationToken ct = default);

    Task<VehicleData?> GetAsync(Guid vehicleId, CancellationToken ct = default);

    /// <summary>The person a new vehicle goes on; null when the user can't change them.</summary>
    Task<string?> GetPersonNameForAddAsync(Guid personId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(VehicleUpdate vehicle, CancellationToken ct = default);
    Task<long> UpdateAsync(VehicleUpdate vehicle, CancellationToken ct = default);
    Task DeleteAsync(Guid personId, Guid vehicleId, long version, CancellationToken ct = default);
}

public sealed record PersonVehiclesData(bool CanEdit, IReadOnlyList<VehicleSummaryData> Vehicles);

public sealed record VehicleSummaryData(Guid Id, string? Make, string? Model, string? Color, string? Plate, string? PlateState, string? Year = null);

public sealed record VehicleData(
    Guid Id, Guid PersonId, string PersonName, string? Make, string? Model, string? Color, string? Plate, string? PlateState,
    string? Notes, bool CanEdit, long Version, string? Year = null);

public sealed record VehicleUpdate(
    Guid Id, Guid PersonId, string? Make, string? Model, string? Color, string? Plate, string? PlateState, string? Notes, long Version,
    string? Year = null);

/// <summary>
/// Related cases (LINK-4): a Director links two cases with a reason. Whoever can see either case
/// sees the other's number and lead, never its contents (LINK-5); only Directors see the reason.
/// </summary>
public interface IRelatedCaseDal
{
    /// <summary>The case's related cases; null when the case can't be seen.</summary>
    Task<RelatedCasesData?> ListAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>Links the case to the case with <paramref name="otherNumber"/>, and alerts both cases' teams.</summary>
    Task<Guid> LinkAsync(Guid caseId, string otherNumber, string reason, CancellationToken ct = default);

    Task UnlinkAsync(Guid caseId, Guid linkId, string? note, CancellationToken ct = default);
}

public sealed record RelatedCasesData(bool CanLink, IReadOnlyList<RelatedCaseData> Links);

/// <param name="CanSee">Whether the user may open the other case.</param>
/// <param name="Reason">Shown to Directors only; null for everyone else.</param>
public sealed record RelatedCaseData(
    Guid LinkId, Guid OtherCaseId, string OtherNumber, bool OtherIsOpen, string? OtherLead, bool CanSee, string? Reason,
    string? LinkedByName, DateTimeOffset LinkedAt);
