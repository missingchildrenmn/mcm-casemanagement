namespace Mcm.CaseManager.Dal;

/// <summary>
/// Sign-in accounts, access codes, requests for access and their approval, users and their
/// roles (ADM-2, ADM-5 to ADM-10; data-model.md "Users, access and audit"). The sign-in methods
/// run before anyone is signed in (system context); the rest need the Administrator role,
/// checked in SQL.
/// </summary>
public interface IAccessDal
{
    // --- Sign-in (no signed-in user yet) ---

    /// <summary>
    /// The user an account belongs to, by provider and subject only (ADM-2), or null. Records
    /// the use and refreshes the email, name and tenant the provider reported.
    /// </summary>
    Task<LoginMatch?> FindLoginAsync(ExternalAccount account, CancellationToken ct = default);

    /// <summary>Where an unknown account stands: no request, waiting, declined, or locked out.</summary>
    Task<AccessRequestState> GetRequestStateAsync(string provider, string subject, CancellationToken ct = default);

    /// <summary>
    /// Makes a request for access with an access code (ADM-5, ADM-6). The code must be unused,
    /// unrevoked and unexpired; a wrong one counts toward the lockout (5 in an hour), and the
    /// fifth alerts the Administrators.
    /// </summary>
    Task<AccessRequestResult> SubmitRequestAsync(
        ExternalAccount account, string nameEntered, byte[] codeHash, CancellationToken ct = default);

    /// <summary>
    /// Makes the code for a new deployment's first Administrator, from the command line. Refused
    /// once an active Administrator exists. The request made with it is approved at once, as an
    /// Administrator, if there is still none then.
    /// </summary>
    Task<DateTime> CreateFirstAdministratorCodeAsync(string madeFor, byte[] codeHash, CancellationToken ct = default);

    // --- Administrator ---

    Task<IReadOnlyList<AccessCodeData>> ListCodesAsync(CancellationToken ct = default);

    /// <summary>Stores a new code's hash; it expires after the access-code setting's days (ADM-6).</summary>
    Task<AccessCodeData> CreateCodeAsync(string madeFor, byte[] codeHash, CancellationToken ct = default);

    /// <summary>Withdraws an unused code.</summary>
    Task RevokeCodeAsync(Guid codeId, CancellationToken ct = default);

    /// <summary>Pending requests, and requests decided in the last 90 days.</summary>
    Task<IReadOnlyList<AccessRequestData>> ListRequestsAsync(CancellationToken ct = default);

    /// <summary>
    /// Approves a request (ADM-7): creates the user, or adds the account to an existing user
    /// (ADM-9), and alerts the Directors (ADM-10). Returns the user's id.
    /// </summary>
    Task<Guid> ApproveRequestAsync(AccessApproval approval, CancellationToken ct = default);

    Task DeclineRequestAsync(Guid requestId, CancellationToken ct = default);

    Task<IReadOnlyList<UserSummaryData>> ListUsersAsync(CancellationToken ct = default);

    Task<UserDetailData> GetUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Saves a user's name, notice email, person record, status, roles and permissions, and
    /// removes the accounts listed. Role, permission and status changes alert the Directors
    /// (ADM-10). The Administrator can't disable themselves or remove their own Administrator role.
    /// </summary>
    Task UpdateUserAsync(UserUpdateData update, CancellationToken ct = default);

    /// <summary>Team members with no user yet, to link a new user to (PER-12).</summary>
    Task<IReadOnlyList<LookupData>> ListUnlinkedPeopleAsync(Guid? keepPersonId, CancellationToken ct = default);

    // --- Alerts (the signed-in user's own) ---

    Task<IReadOnlyList<AlertData>> ListAlertsAsync(CancellationToken ct = default);

    Task MarkAlertReadAsync(Guid alertId, CancellationToken ct = default);
}

/// <summary>Sign-in providers, as stored.</summary>
public static class SignInProviders
{
    public const string Microsoft = "microsoft";
    public const string Google = "google";
    public const string Apple = "apple";

    /// <summary>The development sign-in page's stand-in account (development and test only).</summary>
    public const string Development = "development";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>([Microsoft, Google, Apple, Development], StringComparer.Ordinal);

    public static string DisplayName(string provider) => provider switch
    {
        Microsoft => "Microsoft",
        Google => "Google",
        Apple => "Apple",
        Development => "Development stand-in",
        _ => provider,
    };
}

/// <summary>An account as a sign-in provider reported it. Only provider + subject identify it.</summary>
public sealed record ExternalAccount(string Provider, string Subject, string? TenantId, string? Email, string? Name);

public sealed record LoginMatch(Guid UserId, bool IsActive, Guid LoginId);

public enum AccessRequestState
{
    None,
    Pending,
    Declined,
    LockedOut,

    /// <summary>The account already belongs to a user: sign in instead.</summary>
    HasAccess,
}

public enum AccessRequestResult
{
    Submitted,
    WrongCode,
    LockedOut,
    AlreadyPending,

    /// <summary>A first-administrator code: the account is now the first Administrator.</summary>
    ApprovedAsFirstAdministrator,

    /// <summary>The account already belongs to a user; no code was used.</summary>
    HasAccess,
}

public sealed record AccessCodeData(
    Guid Id,
    string MadeFor,
    DateTime CreatedAt,
    string? CreatedBy,
    DateTime ExpiresAt,
    DateTime? UsedAt,
    DateTime? RevokedAt);

public sealed record AccessRequestData(
    Guid Id,
    string Provider,
    string? TenantId,
    string? ReportedEmail,
    string? ReportedName,
    string NameEntered,
    string CodeMadeFor,
    DateTime RequestedAt,
    string Status,
    string? DecidedBy,
    DateTime? DecidedAt,
    Guid? UserId,
    string? UserName);

/// <summary>
/// Approving a request: either <paramref name="ExistingUserId"/> (add the account to that user,
/// ADM-9) or the new user's details and roles.
/// </summary>
public sealed record AccessApproval(
    Guid RequestId,
    Guid? ExistingUserId,
    string? DisplayName,
    string? NoticeEmail,
    Guid? PersonId,
    IReadOnlyList<string> Roles);

public sealed record UserSummaryData(
    Guid Id,
    string DisplayName,
    bool IsActive,
    DateTime? LastSignIn,
    IReadOnlyList<string> Roles,
    int Accounts);

public sealed record UserLoginData(
    Guid Id,
    string Provider,
    string? Email,
    string? Name,
    DateTime AddedAt,
    DateTime? LastUsed);

public sealed record UserDetailData(
    Guid Id,
    string DisplayName,
    string? NoticeEmail,
    Guid? PersonId,
    string? PersonName,
    bool IsActive,
    DateTime? LastSignIn,
    IReadOnlyList<string> Roles,
    IReadOnlyList<UserLoginData> Logins,
    IReadOnlyList<CredentialData> Credentials,
    bool SecondFactorSetupOpen);

public sealed record UserUpdateData(
    Guid Id,
    string DisplayName,
    string? NoticeEmail,
    Guid? PersonId,
    bool IsActive,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> RemovedLoginIds);

/// <summary>Alert kinds, as stored.</summary>
public static class AlertKinds
{
    public const string AccessChange = "access_change";
    public const string AccessLockout = "access_lockout";
    public const string SecondFactorLockout = "second_factor_lockout";
    public const string SecondFactorReset = "second_factor_reset";
    public const string ClosureRequest = "closure_request";

    /// <summary>A tip was attached to a case of the user's (TIP-6); linked to the tip.</summary>
    public const string NewTip = "new_tip";

    /// <summary>A Director linked a case of the user's as related to another (LINK-4); linked to the user's case.</summary>
    public const string RelatedCase = "related_case";

    /// <summary>The match check found a possible connection between two people (LINK-2); Directors only.</summary>
    public const string PossibleMatch = "possible_match";

    /// <summary>Someone asked the Directors to designate a person as a PEP (PEP-1); linked to the person.</summary>
    public const string PepRequest = "pep_request";

    /// <summary>A PEP was linked to a case or an inquiry (PEP-5); linked to the link, which names the cases.</summary>
    public const string PepLinked = "pep_linked";
}

public sealed record AlertData(
    Guid Id,
    string Kind,
    string? RecordType,
    Guid? RecordId,
    string? RecordLabel,
    DateTime RaisedAt,
    DateTime? ReadAt,
    Guid? PersonId = null,
    IReadOnlyList<Guid>? LookedUpCaseIds = null);
