namespace Mcm.CaseManager.Dal;

/// <summary>
/// Feedback about the app from people testing it, on test and development databases only
/// (refused elsewhere). Everyone signed in may send feedback and see their own; Administrators
/// see everyone's. A triage agent reads it with its own database login and writes back the
/// status, issue link and reply (deploy/runbooks/feedback-triage.md).
/// </summary>
public interface IFeedbackDal
{
    /// <summary>Whether this database takes feedback (development or test).</summary>
    Task<bool> IsOpenAsync(CancellationToken ct = default);

    /// <summary>Stores the user's feedback; refused unless <see cref="IsOpenAsync"/>.</summary>
    Task<Guid> AddAsync(FeedbackNew feedback, CancellationToken ct = default);

    /// <summary>The user's own feedback, newest first.</summary>
    Task<IReadOnlyList<FeedbackData>> ListOwnAsync(CancellationToken ct = default);

    /// <summary>Everyone's feedback, newest first; refused unless the user is an Administrator.</summary>
    Task<IReadOnlyList<FeedbackData>> ListAllAsync(CancellationToken ct = default);
}

public static class FeedbackLimits
{
    public const int Body = 4000;
    public const int Page = 200;
}

/// <param name="PageRoute">The page's route pattern, never its address (no ids, no query string).</param>
/// <param name="PageComponent">The page component's name, such as CaseTimeline.</param>
public sealed record FeedbackNew(string Body, string? PageRoute, string? PageComponent, string? AppVersion);

public sealed record FeedbackData(
    Guid Id,
    DateTime SubmittedAt,
    string UserName,
    string? PageRoute,
    string Body,
    string Status,
    string? IssueUrl,
    string? Reply,
    DateTime? RepliedAt);
