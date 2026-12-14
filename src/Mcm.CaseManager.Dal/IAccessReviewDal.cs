namespace Mcm.CaseManager.Dal;

/// <summary>
/// The quarterly access review (AUD-5): every user with their roles, sign-in accounts, second
/// step, last sign-in and case assignments, and every access change in a period (ADM-10).
/// Directors only.
/// </summary>
public interface IAccessReviewDal
{
    /// <summary>
    /// Null when the user isn't a Director. Case assignments list only cases the Director can
    /// see (mcm.can_see_case); the rest are counted.
    /// </summary>
    Task<AccessReviewData?> GetAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

public static class AccessReviewLimits
{
    /// <summary>The most access changes the review lists; past this, the oldest are left out.</summary>
    public const int Changes = 2000;
}

/// <param name="ChangesTruncated">The period had more than <see cref="AccessReviewLimits.Changes"/> changes; the oldest are left out.</param>
public sealed record AccessReviewData(IReadOnlyList<AccessReviewUserData> Users, IReadOnlyList<AccessChangeData> Changes, bool ChangesTruncated);

/// <param name="Providers">The user's sign-in accounts, by provider (microsoft, google, apple, development).</param>
/// <param name="HasSecondFactor">At least one passkey or authenticator app is registered.</param>
/// <param name="SecondFactorSetupOpen">The user may (and must, to sign in) set up a second step: new, or reset.</param>
/// <param name="SignInsInPeriod">Sign-ins between the period's start and end.</param>
/// <param name="HiddenAssignments">Open assignments on cases the Director can't see (TEAM-11).</param>
public sealed record AccessReviewUserData(
    Guid Id, string Name, bool IsActive, IReadOnlyList<string> Roles, IReadOnlyList<string> Providers,
    bool HasSecondFactor, bool SecondFactorSetupOpen, DateTimeOffset? LastSignIn, int SignInsInPeriod,
    IReadOnlyList<AccessReviewAssignmentData> Assignments, int HiddenAssignments);

public sealed record AccessReviewAssignmentData(Guid CaseId, string CaseNumber, bool CaseOpen, bool IsLead, bool CanEdit);

/// <summary>One access change from the change log.</summary>
/// <param name="Kind">
/// role-added, role-removed, account-added, account-removed, second-step-added,
/// second-step-removed, user-added, disabled, enabled or second-step-reset.
/// </param>
/// <param name="Value">
/// The role (role-*), the provider (account-*) or the kind of second step, passkey or
/// authenticator_app (second-step-added, second-step-removed); null for the other kinds.
/// </param>
public sealed record AccessChangeData(
    DateTimeOffset At, string? ByName, Guid UserId, string UserName, string Kind, string? Value);
