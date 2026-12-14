namespace Mcm.CaseManager.Dal;

/// <summary>
/// Who takes part in a case (CASE-4), the missing-person profile of a subject (CASE-5), the
/// case's external references (CASE-6), and which cases a person is part of (HOME-1, HOME-3).
/// Reading needs <c>mcm.can_see_case</c>, changing needs <c>mcm.can_edit_case</c>, both in SQL.
/// </summary>
public interface ICaseParticipantDal
{
    Task<IReadOnlyList<CaseParticipantData>> ListAsync(Guid caseId, CancellationToken ct = default);

    Task<CaseParticipantData?> GetAsync(Guid caseId, Guid participantId, CancellationToken ct = default);

    /// <summary>Adds a participant; returns the new row's id and version.</summary>
    Task<(Guid Id, long Version)> AddAsync(CaseParticipantUpdate participant, CancellationToken ct = default);

    Task<long> UpdateAsync(CaseParticipantUpdate participant, CancellationToken ct = default);

    Task RemoveAsync(Guid caseId, Guid participantId, CancellationToken ct = default);

    /// <summary>
    /// The user may choose the case's tip contacts (CASE-31): they are its lead contact or a
    /// Director, and may edit it. Others get the default (a law-enforcement contact is one).
    /// </summary>
    Task<bool> CanChooseTipContactsAsync(Guid caseId, CancellationToken ct = default);

    Task<IReadOnlyList<ExternalReferenceData>> ListReferencesAsync(Guid caseId, CancellationToken ct = default);

    Task<ExternalReferenceData?> GetReferenceAsync(Guid caseId, Guid referenceId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddReferenceAsync(ExternalReferenceUpdate reference, CancellationToken ct = default);

    Task<long> UpdateReferenceAsync(ExternalReferenceUpdate reference, CancellationToken ct = default);

    Task RemoveReferenceAsync(Guid caseId, Guid referenceId, CancellationToken ct = default);

    /// <summary>
    /// The profile of a person who is a subject of the case, or an empty one (no id) if none is
    /// recorded yet; null when the case can't be seen or the person isn't one of its subjects.
    /// </summary>
    Task<MissingPersonProfileData?> GetProfileAsync(Guid caseId, Guid personId, CancellationToken ct = default);

    /// <summary>Saves the profile of one of the case's subjects; returns its id and version.</summary>
    Task<(Guid Id, long Version)> SaveProfileAsync(MissingPersonProfileUpdate profile, CancellationToken ct = default);

    /// <summary>
    /// The cases a person takes part in that the user may see, and how many others there are
    /// (HOME-3). For a person whose client side the user may not see, nothing at all (TEAM-9).
    /// </summary>
    Task<PersonCasesData> ListForPersonAsync(Guid personId, CancellationToken ct = default);
}

public static class ParticipantRoles
{
    public const string Subject = "subject";
    public const string ReportingParty = "reporting_party";
    public const string ParentGuardian = "parent_guardian";
    public const string Relative = "relative";
    public const string Friend = "friend";
    public const string LawEnforcement = "law_enforcement";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All =
        [Subject, ReportingParty, ParentGuardian, Relative, Friend, LawEnforcement, Other];

    public static string DisplayName(string role) => role switch
    {
        Subject => "Subject (missing person)",
        ReportingParty => "Reporting party",
        ParentGuardian => "Parent or guardian",
        Relative => "Relative",
        Friend => "Friend",
        LawEnforcement => "Law-enforcement contact",
        Other => "Other",
        _ => role,
    };
}

public static class AgeGroups
{
    public const string Adult = "adult";
    public const string Minor = "minor";
}

public static class ExternalReferenceKinds
{
    public const string LawEnforcement = "law_enforcement";
    public const string Ncic = "ncic";
    public const string Ncmec = "ncmec";
    public const string Namus = "namus";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [LawEnforcement, Ncic, Ncmec, Namus, Other];

    public static string DisplayName(string kind) => kind switch
    {
        LawEnforcement => "Law-enforcement report",
        Ncic => "NCIC",
        Ncmec => "NCMEC",
        Namus => "NamUs",
        Other => "Other",
        _ => kind,
    };
}

public sealed record CaseParticipantData(
    Guid Id, Guid CaseId, Guid PersonId, string PersonName, DateOnly? BirthDate, int? BirthYear,
    string Role, DateOnly? FromOn, DateOnly? ToOn, string? Notes, bool IsTipContact,
    string? AgeGroup, string? AgeGroupReason, string? AgeGroupSetBy, DateTimeOffset? AgeGroupSetAt, long Version,
    DateOnly AgeOnDate, bool DoNotDisclose = false);

public sealed record CaseParticipantUpdate(
    Guid Id, Guid CaseId, Guid PersonId, string Role, DateOnly? FromOn, DateOnly? ToOn, string? Notes,
    bool IsTipContact, string? AgeGroup, string? AgeGroupReason, long Version);

public sealed record ExternalReferenceData(
    Guid Id, Guid CaseId, string Kind, string? Agency, string ReferenceNumber, string? Notes, long Version);

public sealed record ExternalReferenceUpdate(
    Guid Id, Guid CaseId, string Kind, string? Agency, string ReferenceNumber, string? Notes, long Version);

public sealed record MissingPersonProfileData(
    Guid? Id, Guid PersonId, string PersonName, string? Height, string? Weight, string? Build, string? Hair, string? Eyes,
    string? DistinguishingFeatures, string? RiskNotes, DateTimeOffset? LastSeenAt, string? LastSeenLocation,
    string? Circumstances, bool CanEdit, bool FromEarlierCase, long Version);

public sealed record MissingPersonProfileUpdate(
    Guid CaseId, Guid PersonId, string? Height, string? Weight, string? Build, string? Hair, string? Eyes,
    string? DistinguishingFeatures, string? RiskNotes, DateTimeOffset? LastSeenAt, string? LastSeenLocation,
    string? Circumstances, long? Version);

/// <summary>A case a person takes part in, as their page lists it.</summary>
public sealed record PersonCaseData(Guid CaseId, string Number, string Status, string Role, string? LeadName);

/// <summary>The cases the user may see, and how many others the person is part of (HOME-3).</summary>
public sealed record PersonCasesData(IReadOnlyList<PersonCaseData> Visible, int OtherCount);
