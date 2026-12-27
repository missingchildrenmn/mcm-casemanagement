namespace Mcm.CaseManager.Dal;

/// <summary>
/// MCM's intake form on an inquiry (CASE-1, INQ-13), filled in over one call or several. The age as
/// given, the police agency and the police case number are the inquiry's own.
/// </summary>
public sealed record IntakeFormData
{
    public string? GivenName { get; init; }
    public string? MiddleName { get; init; }
    public string? FamilyName { get; init; }
    public string? AdditionalJurisdictions { get; init; }
    public string? OfficerName { get; init; }
    public string? OfficerPhone { get; init; }
    public string? AgencyAddress { get; init; }
    public string? NcicNumber { get; init; }
    public string? NcmecNumber { get; init; }
    public string? VehicleYear { get; init; }
    public string? VehicleMake { get; init; }
    public string? VehicleModel { get; init; }
    public string? VehicleColor { get; init; }
    public string? VehiclePlate { get; init; }
    public string? VehiclePlateState { get; init; }
    public string? RequesterGivenName { get; init; }
    public string? RequesterFamilyName { get; init; }
    public string? RequesterAddress { get; init; }
    public string? RequesterPhone { get; init; }
    public string? RequesterEmail { get; init; }
    public string? RequesterRelation { get; init; }
    public DateTime? BirthDate { get; init; }

    /// <summary>The date of disappearance, when only the date is known.</summary>
    public DateTime? MissingOn { get; init; }

    public MissingPersonDetails Details { get; init; } = MissingPersonDetails.None;

    public IReadOnlyList<IntakeContactData> Contacts { get; init; } = [];

    /// <summary>The intake was accepted: the form went on the case and doesn't change any more.</summary>
    public bool Locked { get; init; }

    /// <summary>No form yet.</summary>
    public static readonly IntakeFormData None = new();
}

/// <summary>One of the form's additional permitted contacts.</summary>
public sealed record IntakeContactData(
    Guid Id, string? GivenName, string? FamilyName, string? Address, string? Phone, string? Email, string? Relation);
