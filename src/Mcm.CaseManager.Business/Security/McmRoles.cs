using System.Security.Claims;

namespace Mcm.CaseManager.Business.Security;

/// <summary>
/// Roles and permissions (requirements section 1), as stored in <c>mcm.app_user_role</c> and
/// as role claims on the signed-in principal. Roles come only from the app's database (ADM-8).
/// </summary>
public static class McmRoles
{
    public const string Director = "director";
    public const string Intake = "intake";
    public const string CaseWorker = "case_worker";
    public const string Administrator = "administrator";
    public const string Reporter = "reporter";

    /// <summary>Roles that work with records (everyone except Administrator and Reporter).</summary>
    public static readonly string[] RecordRoles = [Director, Intake, CaseWorker];

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>([Director, Intake, CaseWorker, Administrator, Reporter], StringComparer.Ordinal);

    /// <summary>
    /// The roles a user effectively holds: a case worker has every intake ability, and a
    /// Director has every case worker ability (the same rule as <c>mcm.user_has_role</c>).
    /// </summary>
    public static IReadOnlySet<string> Expand(IEnumerable<string> stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var roles = new HashSet<string>(stored.Where(All.Contains), StringComparer.Ordinal);
        if (roles.Contains(Director))
            roles.Add(CaseWorker);
        if (roles.Contains(CaseWorker))
            roles.Add(Intake);
        return roles;
    }

    public static string DisplayName(string role) => role switch
    {
        Director => "Director",
        Intake => "Intake team",
        CaseWorker => "Case worker",
        Administrator => "Administrator",
        Reporter => "Reporter",
        McmPermissions.Download => "Download",
        McmPermissions.Export => "Export",
        _ => role,
    };
}

/// <summary>Extra permissions granted to named people only (requirements section 1).</summary>
public static class McmPermissions
{
    public const string Download = "download";
    public const string Export = "export";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>([Download, Export], StringComparer.Ordinal);

    public static bool Has(ClaimsPrincipal principal, string permission)
        => principal?.HasClaim(McmClaimTypes.Permission, permission) == true;
}

public static class McmClaimTypes
{
    /// <summary>The user's <c>app_user</c> id.</summary>
    public const string UserId = "mcm:user_id";

    /// <summary>The sign-in session id, recorded in the access log (AUD-2, AUD-10).</summary>
    public const string SessionId = "mcm:session_id";

    /// <summary>The sign-in account (<c>user_login</c> id) the session started with (ADM-9).</summary>
    public const string LoginId = "mcm:login_id";

    /// <summary>A permission (Download, Export).</summary>
    public const string Permission = "mcm:permission";
}
