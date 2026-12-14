namespace Mcm.CaseManager.Dal;

/// <summary>
/// Merging two person records that are the same person (PER-6, LINK-3). Directors only, for two
/// records they may see, neither their own; everything linked to the merged record moves to the
/// kept one in one transaction (mcm.merge_people), and the merged record stays as a trace.
/// </summary>
public interface IPersonMergeDal
{
    /// <summary>Both records side by side; null when either can't be merged by this user.</summary>
    Task<MergePreviewData?> PreviewAsync(Guid personA, Guid personB, CancellationToken ct = default);

    /// <summary>Merges <paramref name="mergedId"/> into <paramref name="keptId"/>; returns the merge's id.</summary>
    Task<Guid> MergeAsync(Guid keptId, Guid mergedId, string reason, Guid? candidateId, CancellationToken ct = default);

    /// <summary>The record a merged record now lives in, when the user may see it; else null.</summary>
    Task<Guid?> MergedIntoAsync(Guid personId, CancellationToken ct = default);
}

public sealed record MergePreviewData(MergePersonData PersonA, MergePersonData PersonB, Guid? CandidateId);

/// <param name="Cases">The case numbers the person is on.</param>
public sealed record MergePersonData(
    Guid Id, string Name, DateTime? BirthDate, int? BirthYear, IReadOnlyList<string> OtherNames, int ContactMethods,
    IReadOnlyList<string> Cases, int Inquiries, int Files, bool HasUser, bool IsTeamPerson);

/// <summary>Messages shared by the merge layers.</summary>
public static class MergeMessages
{
    public const string CantMerge = "One of the records doesn't exist or was already merged, or you can't merge it: a Director merges only records they see in full, with every case and inquiry they are on, and never their own.";
}
