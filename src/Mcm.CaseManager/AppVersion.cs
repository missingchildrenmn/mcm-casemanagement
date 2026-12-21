using System.Reflection;

namespace Mcm.CaseManager;

/// <summary>The app's version (Directory.Build.props), without any build suffix.</summary>
public static class AppVersion
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        var informational = typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
            return typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        // The SDK may append "+<commit>"; the page shows the number people talk about.
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}
