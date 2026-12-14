namespace Mcm.CaseManager.Dal;

/// <summary>
/// The Directors' consolidated file of a PEP (PEP-11) and its highlights (PEP-13): everything MCM
/// knows about the person, drawn from every case and inquiry. Directors only (PEP-14). Every
/// check is made again in SQL.
/// </summary>
public interface IPepConsolidatedDal
{
    /// <summary>The consolidated file, or null unless the user is a Director who may see the person's file.</summary>
    Task<PepConsolidatedData?> GetAsync(Guid personId, CancellationToken ct = default);

    /// <summary>Marks an item on the file as a highlight, or changes its comment.</summary>
    Task<Guid> MarkAsync(Guid personId, string itemKind, Guid itemId, string? comment, CancellationToken ct = default);

    /// <summary>Removes a highlight.</summary>
    Task UnmarkAsync(Guid personId, Guid highlightId, CancellationToken ct = default);
}

public static class PepItemKinds
{
    public const string Participation = "case_participant";
    public const string Finding = "background_finding";
    public const string Inquiry = "inquiry";
    public const string Activity = "activity";
    public const string Document = "document";
    public static readonly IReadOnlyList<string> All = [Participation, Finding, Inquiry, Activity, Document];
    /// <summary>The column's limit, so a comment merges joined (PER-6) can still be edited.</summary>
    public const int CommentLength = 10000;
}

public sealed record PepConsolidatedData(
    Guid PersonId,
    string Name,
    DateOnly? BirthDate,
    int? BirthYear,
    IReadOnlyList<PepItemData> Items,
    IReadOnlyList<PepIdentityData> Identity,
    IReadOnlyList<PepLostHighlightData> LostHighlights);

/// <summary>
/// A highlight whose item is no longer on the file (unlinked, removed or moved to someone else):
/// shown so a Director can remove it. It comes back with its item if the item is linked again.
/// </summary>
public sealed record PepLostHighlightData(Guid HighlightId, string Kind, string? Comment, DateTimeOffset MarkedAt);

/// <summary>Something drawn from a case or inquiry (PEP-11).</summary>
/// <param name="Title">What it is, such as a role, a record type or a file name.</param>
/// <param name="Detail">More about it, such as a finding's description; may be null.</param>
/// <param name="CaseId">The case it is on, if any.</param>
/// <param name="InquiryId">The inquiry it is on, if any.</param>
/// <param name="Unconfirmed">A finding whose match isn't confirmed (BGC-2): shown as a possible match.</param>
public sealed record PepItemData(
    string Kind,
    Guid Id,
    DateTimeOffset? At,
    Guid? CaseId,
    string? CaseNumber,
    Guid? InquiryId,
    string? InquiryNumber,
    string Title,
    string? Detail,
    bool Unconfirmed,
    Guid? HighlightId,
    string? HighlightComment);

/// <summary>A name, alias, contact detail or vehicle (PEP-11), including those from merged records.</summary>
/// <param name="Section">name, contact or vehicle.</param>
/// <param name="RelatedPersonId">For a relationship (PER-7), the other person, who is named too.</param>
public sealed record PepIdentityData(string Section, string Kind, string Value, string? Note, Guid? RelatedPersonId = null);
