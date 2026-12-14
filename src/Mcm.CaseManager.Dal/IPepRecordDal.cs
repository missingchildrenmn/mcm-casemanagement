namespace Mcm.CaseManager.Dal;

/// <summary>Outside records on a PEP's file (PEP-3, PEP-4, PEP-14). Every check is made again in SQL.</summary>
public interface IPepRecordDal
{
    /// <summary>The records the user may see on the person's file; null when they can't see the file.</summary>
    Task<IReadOnlyList<PepRecordData>?> ListAsync(Guid personId, CancellationToken ct = default);

    /// <summary>A record, or null when the user may not see it.</summary>
    Task<PepRecordData?> GetAsync(Guid recordId, CancellationToken ct = default);

    /// <summary>Whether the user may add records to the person's file (a Director who sees it).</summary>
    Task<bool> CanAddAsync(Guid personId, CancellationToken ct = default);

    Task<(Guid Id, long Version)> AddAsync(PepRecordUpdate record, CancellationToken ct = default);

    Task<long> UpdateAsync(PepRecordUpdate record, CancellationToken ct = default);

    /// <summary>Adds someone involved: a person record or a name (PEP-3).</summary>
    Task<Guid> AddPersonAsync(Guid recordId, Guid? personId, string? name, string? role, CancellationToken ct = default);

    Task RemovePersonAsync(Guid recordId, Guid involvedId, CancellationToken ct = default);
}

public static class PepRecordValues
{
    public const string Shared = "shared";
    public const string DirectorsOnly = "directors";
    public static readonly IReadOnlyList<string> Kinds = ["missing_incident", "allegation", "charge", "conviction", "protection_order", "other"];
    public static readonly IReadOnlyList<string> LegalStatuses = ["alleged", "charged", "convicted", "dismissed", "unknown"];
    public static readonly IReadOnlyList<string> Sources = ["public_record", "law_enforcement", "news_report", "family_report", "other"];
    public static readonly IReadOnlyList<string> Confidences = ["confirmed", "likely", "possible"];
    public static readonly IReadOnlyList<string> MatchedOn = ["name", "date_of_birth", "address", "photo", "other"];

    /// <summary>PEP-4: kinds that always say where they stand legally.</summary>
    public static bool NeedsLegalStatus(string? kind) => kind is "allegation" or "charge";
}

public sealed record PepRecordData(
    Guid Id,
    Guid PersonId,
    string PersonName,
    string Kind,
    DateOnly? RecordDate,
    string? Jurisdiction,
    string? RecordNumber,
    string Description,
    string? LegalStatus,
    IReadOnlyList<string> MatchedOn,
    string MatchConfidence,
    string Source,
    string Visibility,
    string? RecordedByName,
    DateTimeOffset RecordedAt,
    IReadOnlyList<PepRecordPersonData> People,
    int FileCount,
    bool CanEdit,
    long Version);

/// <param name="PersonId">A person record the user may open, or null for a name.</param>
public sealed record PepRecordPersonData(Guid Id, Guid? PersonId, string Name, string? Role);

public sealed record PepRecordUpdate(
    Guid Id,
    Guid PersonId,
    string Kind,
    DateOnly? RecordDate,
    string? Jurisdiction,
    string? RecordNumber,
    string Description,
    string? LegalStatus,
    IReadOnlyList<string> MatchedOn,
    string MatchConfidence,
    string Source,
    string Visibility,
    long Version);
