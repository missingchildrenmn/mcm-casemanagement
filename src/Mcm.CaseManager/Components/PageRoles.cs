using System.Reflection;
using Mcm.CaseManager.Business.Security;
using Microsoft.AspNetCore.Authorization;

namespace Mcm.CaseManager.Components;

/// <summary>
/// The roles a page's <c>[Authorize(Roles = ...)]</c> allows, and how to say so in plain words:
/// admin pages say they need the Administrator role, and a refused page says whose page it is.
/// </summary>
public static class PageRoles
{
    /// <summary>The roles the page allows; empty when the page allows any signed-in user.</summary>
    public static IReadOnlyList<string> Of(Type? pageType)
    {
        if (pageType is null)
            return [];
        // Every [Authorize] must pass, so the allowed roles are those every attribute with roles names.
        IEnumerable<string>? allowed = null;
        foreach (var attribute in pageType.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
        {
            if (string.IsNullOrWhiteSpace(attribute.Roles))
                continue;
            var roles = attribute.Roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            allowed = allowed is null ? roles : allowed.Intersect(roles, StringComparer.Ordinal);
        }
        return allowed?.Distinct(StringComparer.Ordinal).ToList() ?? [];
    }

    /// <summary>True when only Administrators may open the page.</summary>
    public static bool IsAdminPage(IReadOnlyList<string> roles) => roles is [McmRoles.Administrator];

    /// <summary>"Administrators", "Directors and Administrators", "Directors, the intake team and case workers".</summary>
    public static string Describe(IReadOnlyList<string> roles)
    {
        var names = roles.Select(Plural).ToList();
        return names.Count switch
        {
            0 => string.Empty,
            1 => names[0],
            _ => string.Join(", ", names[..^1]) + " and " + names[^1],
        };
    }

    private static string Plural(string role) => role switch
    {
        McmRoles.Director => "Directors",
        McmRoles.Intake => "the intake team",
        McmRoles.CaseWorker => "case workers",
        McmRoles.Administrator => "Administrators",
        McmRoles.Reporter => "Reporters",
        _ => McmRoles.DisplayName(role),
    };
}
