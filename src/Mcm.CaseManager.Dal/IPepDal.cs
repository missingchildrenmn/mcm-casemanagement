namespace Mcm.CaseManager.Dal;

/// <summary>Previously encountered persons (PEP-1 to PEP-10). Every check is made again in SQL.</summary>
public interface IPepDal
{
    /// <summary>What the current user may know and do about a person's PEP status; null when they can't see the person.</summary>
    Task<PepStatusData?> GetStatusAsync(Guid personId, CancellationToken ct = default);

    /// <summary>The file (PEP-2, PEP-6), or null when the user may not see it.</summary>
    Task<PepFileData?> GetFileAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Designates the person (PEP-1). Directors only.</summary>
    Task DesignateAsync(Guid personId, string reason, CancellationToken ct = default);

    /// <summary>Closes the open designation (PEP-1). Directors only.</summary>
    Task CloseAsync(Guid personId, string reason, CancellationToken ct = default);

    /// <summary>
    /// PEP-8: every file the user may open (Directors: all, open or closed; case workers: open
    /// designations on a case they're assigned to), with counts of what the user would see in it.
    /// </summary>
    Task<IReadOnlyList<PepListData>> ListFilesAsync(CancellationToken ct = default);

    /// <summary>Asks the Directors to designate someone linked to a case the user can see (PEP-1).</summary>
    Task<Guid> RequestAsync(Guid personId, Guid caseId, string note, CancellationToken ct = default);
}

public static class PepLimits
{
    public const int Reason = 2000;
}

/// <param name="IsPep">Designated, as far as this user may be told (PEP-6, PEP-10).</param>
/// <param name="CanSeeFile">May open the file (PEP-6).</param>
/// <param name="CanDesignate">A Director who may designate or close (PEP-1).</param>
/// <param name="RequestCases">Cases this user can see that the person is linked to, to ask about (PEP-1).</param>
/// <param name="DoNotDisclose">PER-8: the person's whereabouts and contact details aren't shared (shown with client data).</param>
public sealed record PepStatusData(bool IsPep, bool CanSeeFile, bool CanDesignate, IReadOnlyList<PepCaseChoice> RequestCases,
    bool DoNotDisclose = false);

public sealed record PepCaseChoice(Guid CaseId, string Number);

/// <param name="Full">The Directors' view (PEP-6): designation reasons, every inquiry.</param>
public sealed record PepFileData(
    Guid PersonId,
    string Name,
    bool Full,
    bool IsOpen,
    IReadOnlyList<PepDesignationData> Designations,
    IReadOnlyList<PepCaseData> Cases,
    IReadOnlyList<PepInquiryData> Inquiries,
    IReadOnlyList<PepCaseStatusData> CaseStatusChanges);

/// <summary>A linked case the user may open closed, or reopened (PEP-8's timeline): when, and nothing else.</summary>
public sealed record PepCaseStatusData(Guid CaseId, DateTimeOffset ChangedAt, bool Closed);

/// <param name="Reason">Directors only.</param>
/// <param name="CloseReason">Directors only.</param>
public sealed record PepDesignationData(
    DateTimeOffset DesignatedAt, string? DesignatedBy, string? Reason, DateTimeOffset? ClosedAt, string? ClosedBy, string? CloseReason);

/// <summary>A linked case: its number, category, status, dates and lead only (PEP-6, PEP-8); CanOpen when the user may see it.</summary>
public sealed record PepCaseData(Guid CaseId, string Number, string? Category, bool IsOpen, string? Lead, string Roles, bool CanOpen,
    DateTimeOffset OpenedAt, DateTimeOffset? ClosedAt);

/// <param name="DesignatedAt">The latest designation.</param>
/// <param name="Cases">Linked cases, as the file shows them to this user.</param>
/// <param name="Records">Outside records this user may see.</param>
/// <param name="Inquiries">Inquiries and tips, as the file shows them to this user.</param>
public sealed record PepListData(Guid PersonId, string Name, bool IsOpen, DateTimeOffset DesignatedAt, int Cases, int Records, int Inquiries, bool DoNotDisclose = false);

public sealed record PepInquiryData(Guid InquiryId, string Number, string Type, DateTimeOffset ReceivedAt, string Role);
