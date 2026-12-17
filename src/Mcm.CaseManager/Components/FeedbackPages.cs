using System.Collections.Frozen;
using System.Reflection;
using Microsoft.AspNetCore.Components;

namespace Mcm.CaseManager.Components;

/// <summary>
/// Which page feedback is about, as its route pattern (such as <c>/cases/{id:guid}/timeline</c>)
/// and component name: never the address, so no record ids or query strings are recorded. Only
/// patterns and names of the app's own pages are accepted.
/// </summary>
public static class FeedbackPages
{
    private static readonly FrozenDictionary<string, string[]> RoutesByComponent = typeof(FeedbackPages).Assembly
        .GetTypes()
        .Where(t => typeof(IComponent).IsAssignableFrom(t) && !t.IsAbstract)
        .Select(t => (t.Name, Routes: t.GetCustomAttributes<RouteAttribute>().Select(r => r.Template).ToArray()))
        .Where(t => t.Routes.Length > 0)
        .GroupBy(t => t.Name, StringComparer.Ordinal)
        .ToFrozenDictionary(g => g.Key, g => g.SelectMany(t => t.Routes).ToArray(), StringComparer.Ordinal);

    /// <summary>
    /// The link to the feedback form for the page the user is on: <paramref name="pageType"/> is
    /// the routed page, <paramref name="relativePath"/> the address relative to the base, used
    /// only to choose among the page's patterns.
    /// </summary>
    public static string LinkFor(Type? pageType, string relativePath)
    {
        if (pageType is null || !RoutesByComponent.TryGetValue(pageType.Name, out var routes))
            return "feedback";
        var route = Match(routes, relativePath) ?? routes[0];
        return $"feedback?page={Uri.EscapeDataString(route)}&component={Uri.EscapeDataString(pageType.Name)}";
    }

    /// <summary>The pattern and name if they are one of the app's pages; otherwise empty strings.</summary>
    public static (string Route, string Component) Validate(string? route, string? component)
    {
        if (component is null || !RoutesByComponent.TryGetValue(component, out var routes))
            return (string.Empty, string.Empty);
        return (route is not null && routes.Contains(route, StringComparer.Ordinal) ? route : string.Empty, component);
    }

    /// <summary>Literal segments match by name, parameters any value; {x?} may be missing and {*x} takes the rest.</summary>
    private static bool Matches(string[] segments, string[] parts)
    {
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.StartsWith("{*", StringComparison.Ordinal))
                return true;
            if (i >= parts.Length)
                return segment.StartsWith('{') && segment.EndsWith("?}", StringComparison.Ordinal);
            if (!segment.StartsWith('{') && !string.Equals(segment, Uri.UnescapeDataString(parts[i]), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return parts.Length == segments.Length;
    }

    private static string? Match(string[] routes, string relativePath)
    {
        var path = relativePath.Split('?', '#')[0].Trim('/');
        var parts = path.Length == 0 ? [] : path.Split('/');
        foreach (var route in routes)
        {
            if (Matches(route.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries), parts))
                return route;
        }
        return null;
    }
}
