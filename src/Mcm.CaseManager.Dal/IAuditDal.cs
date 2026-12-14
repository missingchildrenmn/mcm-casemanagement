namespace Mcm.CaseManager.Dal;

/// <summary>The access log (requirements AUD-2) and hash-chain checks (AUD-3).</summary>
public interface IAuditDal
{
    /// <summary>
    /// Records what the current user looked at or did. Written on its own connection and
    /// committed at once, so it stays even if the current transaction is rolled back; it carries
    /// that transaction's request id.
    /// </summary>
    Task WriteAccessAsync(AccessLogEntry entry, CancellationToken ct = default);

    /// <summary>Walks one chain ("change" or "access") and reports the first break, if any.</summary>
    Task<ChainCheckResult> VerifyChainAsync(string chain, CancellationToken ct = default);
}

/// <summary>Access-log actions, as stored (data-model.md "Audit").</summary>
public static class AccessAction
{
    public const string View = "view";
    public const string ViewFile = "view-file";
    public const string Download = "download";
    public const string Search = "search";
    public const string CaseLookup = "case-lookup";
    public const string Report = "report";
    public const string Export = "export";
    public const string SignIn = "sign-in";
    public const string SignOut = "sign-out";
    public const string SessionTimeout = "session-timeout";
    public const string AccessDenied = "access-denied";

    /// <summary>A sign-in by an account without access, or of a disabled user (AUD-10).</summary>
    public const string SignInRefused = "sign-in-refused";

    /// <summary>A request for access was made (ADM-5).</summary>
    public const string AccessRequest = "access-request";

    /// <summary>A wrong access code (ADM-6).</summary>
    public const string AccessCodeWrong = "access-code-wrong";

    /// <summary>A wrong authenticator-app code at sign-in (SEC-1).</summary>
    public const string SecondFactorWrong = "second-factor-wrong";
}

/// <summary>
/// One access-log entry. <paramref name="Detail"/> may hold search criteria or a report name;
/// it is stored only in the protected access log, never written to server logs (SEC-8).
/// </summary>
public sealed record AccessLogEntry(
    string Action,
    string? RecordType = null,
    IReadOnlyList<Guid>? RecordIds = null,
    Guid? CaseId = null,
    string? Detail = null,
    Guid? UserId = null,
    string? SessionId = null);

public sealed record ChainCheckResult(string Chain, long EntriesChecked, long? FirstBrokenId, string? Problem)
{
    public bool IsIntact => FirstBrokenId is null;
}
