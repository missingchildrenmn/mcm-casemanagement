using System.Globalization;

namespace Mcm.CaseManager.Business.Team;

/// <summary>How team details are written on screen.</summary>
public static class TeamText
{
    /// <summary>"(since March 5, 2024)", "(March 2, 2020 to June 30, 2023)", or empty when no dates are known.</summary>
    public static string Dates(DateTime? started, DateTime? ended)
    {
        static string D(DateTime d) => d.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));
        return (started, ended) switch
        {
            ({ } s, { } e) => $"({D(s)} to {D(e)})",
            ({ } s, null) => $"(since {D(s)})",
            (null, { } e) => $"(until {D(e)})",
            _ => string.Empty,
        };
    }
}
