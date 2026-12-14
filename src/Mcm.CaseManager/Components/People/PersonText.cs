using System.Globalization;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components.People;

/// <summary>How people's details are written on screen.</summary>
public static class PersonText
{
    /// <summary>"3/7/2011 (age 15)", "about 2010 (about 16)" or "—".</summary>
    public static string Born(DateTime? birthDate, int? birthYear)
    {
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        var age = PersonValues.AgeText(birthDate, birthYear, today);
        if (birthDate is { } d)
            return $"{d.ToString("M/d/yyyy", CultureInfo.InvariantCulture)}{(age is null ? "" : $" (age {age})")}";
        if (birthYear is { } y)
            return $"about {y.ToString(CultureInfo.InvariantCulture)}{(age is null ? "" : $" ({age})")}";
        return "—";
    }
}
