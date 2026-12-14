namespace Mcm.CaseManager.Dal;

/// <summary>
/// The app's own second factor (SEC-1): a user's passkeys and authenticator apps. The sign-in
/// methods run after the provider sign-in, before the app's cookie is issued, as the user being
/// signed in (the provider has already shown who they are); the reset needs the Administrator
/// role, checked in SQL.
/// </summary>
public interface ISecondFactorDal
{
    // --- Sign-in ---

    /// <summary>The setting for SEC-1's exception: accounts in MCM's Microsoft 365 organization skip the second factor.</summary>
    Task<bool> SkipForMcmTenantAsync(CancellationToken ct = default);

    /// <summary>The user's passkeys and authenticator apps, oldest first.</summary>
    Task<IReadOnlyList<CredentialData>> ListAsync(Guid userId, CancellationToken ct = default);

    /// <summary>A passkey's stored public key and counter, by its credential id, or null.</summary>
    Task<PasskeyData?> FindPasskeyAsync(byte[] credentialId, CancellationToken ct = default);

    /// <summary>The user's authenticator apps with their (still encrypted) secrets.</summary>
    Task<IReadOnlyList<AuthenticatorAppData>> ListAuthenticatorAppsAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Whether the user may set up a second factor now: open for a new user until their first
    /// sign-in, and again after the Administrator's reset.
    /// </summary>
    Task<bool> IsSetupOpenAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Closes the setup after a sign-in that skipped the second factor (MCM's Microsoft 365).</summary>
    Task CloseSetupAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Registers the user's first second factor and closes the setup. Refused (false) unless
    /// the setup is open and the user has none: otherwise whoever holds one of the user's
    /// provider accounts could add their own.
    /// </summary>
    Task<bool> AddFirstPasskeyAsync(Guid userId, string name, byte[] credentialId, byte[] publicKey, long signCount, CancellationToken ct = default);

    /// <inheritdoc cref="AddFirstPasskeyAsync"/>
    Task<bool> AddFirstAuthenticatorAppAsync(Guid userId, string name, byte[] protectedSecret, long step, CancellationToken ct = default);

    /// <summary>Records a passkey's use and its new signature counter.</summary>
    Task RecordPasskeyUseAsync(Guid credentialId, long signCount, CancellationToken ct = default);

    /// <summary>
    /// Tries an authenticator-app code, one attempt at a time per user, so the lockout can't be
    /// outrun with requests sent at once: refused while locked (5 wrong codes in the last hour);
    /// <paramref name="match"/> (which decrypts and compares, without touching the database)
    /// names the app and time step the code matches, or null. A match is accepted once per time
    /// step; no match counts toward the lockout, and the one that reaches it alerts the
    /// Administrators.
    /// </summary>
    Task<CodeAttemptResult> TryCodeAsync(
        Guid userId, Func<IReadOnlyList<AuthenticatorAppData>, (Guid CredentialId, long Step)?> match, CancellationToken ct = default);

    /// <summary>Wrong codes by the user in the last hour.</summary>
    Task<int> RecentFailuresAsync(Guid userId, CancellationToken ct = default);

    // --- Administrator ---

    /// <summary>
    /// Removes all of a user's second factors and opens the setup (SEC-1): they register a new one
    /// the next time they sign in. Clears their wrong-code count. Alerts the Directors (ADM-10).
    /// </summary>
    Task ResetAsync(Guid userId, CancellationToken ct = default);
}

public static class CredentialKinds
{
    public const string Passkey = "passkey";
    public const string AuthenticatorApp = "authenticator_app";

    public static string DisplayName(string kind) => kind switch
    {
        Passkey => "Passkey",
        AuthenticatorApp => "Authenticator app",
        _ => kind,
    };
}

public enum CodeAttemptResult
{
    Accepted,

    /// <summary>The code (or a later one) was already used.</summary>
    AlreadyUsed,

    Wrong,

    /// <summary>Wrong, and this one reached the lockout.</summary>
    LockedOut,

    /// <summary>Not tried: the lockout was already reached.</summary>
    RefusedWhileLocked,
}

public sealed record CredentialData(
    Guid Id,
    string Kind,
    string Name,
    byte[]? CredentialId,
    DateTime CreatedAt,
    DateTime? LastUsed);

public sealed record PasskeyData(Guid Id, Guid UserId, byte[] CredentialId, byte[] PublicKey, long SignCount);

public sealed record AuthenticatorAppData(Guid Id, byte[] ProtectedSecret, long? LastStep);
