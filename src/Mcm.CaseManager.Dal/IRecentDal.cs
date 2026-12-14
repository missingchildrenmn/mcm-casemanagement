namespace Mcm.CaseManager.Dal;

/// <summary>The current user's recently viewed records, for the "my work" screen (HOME-2).</summary>
public interface IRecentDal
{
    /// <summary>
    /// People and inquiries the user opened recently, newest first, read from their own entries
    /// in the access log and filtered by what they may still see.
    /// </summary>
    Task<IReadOnlyList<RecentViewData>> ListRecentlyViewedAsync(int limit, CancellationToken ct = default);
}

public sealed record RecentViewData(string RecordType, Guid RecordId, string Label, DateTimeOffset ViewedAt);
