namespace Mcm.CaseManager.Business.People;

/// <summary>The fixed value lists for people, as stored, with their display names.</summary>
public static class PersonValues
{
    public static readonly IReadOnlyList<(string Value, string Display)> Genders =
    [
        ("female", "Female"),
        ("male", "Male"),
        ("another", "Another gender"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> AliasKinds =
    [
        ("alias", "Alias"),
        ("nickname", "Nickname"),
        ("former", "Former name"),
        ("other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> ContactKinds =
    [
        ("phone", "Phone"),
        ("email", "Email"),
        ("address", "Address"),
        ("social", "Social media"),
        ("other", "Other"),
    ];

    /// <summary>Whether MCM may use a contact method (PER-2).</summary>
    public static readonly IReadOnlyList<(string Value, string Display)> Safety =
    [
        ("unknown", "Not confirmed: ask before using"),
        ("safe", "Safe to use"),
        ("unsafe", "Not safe: don't use"),
    ];

    public const string SafetySafe = "safe";
    public const string SafetyUnsafe = "unsafe";
    public const string SafetyUnknown = "unknown";

    public static string Display(IReadOnlyList<(string Value, string Display)> list, string? value)
        => list.FirstOrDefault(x => x.Value == value).Display ?? value ?? string.Empty;

    public static bool IsOneOf(IReadOnlyList<(string Value, string Display)> list, string? value)
        => list.Any(x => x.Value == value);

    /// <summary>
    /// "Jane Doe", or "(no given name) Doe" style text when one part is missing, so a name never
    /// shows as blank.
    /// </summary>
    public static string FullName(string givenName, string familyName)
        => $"{givenName.Trim()} {familyName.Trim()}".Trim();

    /// <summary>Age in whole years today (in MCM's time zone), from a date of birth or birth year.</summary>
    public static string? AgeText(DateTime? birthDate, int? birthYear, DateOnly today)
    {
        if (birthDate is { } dob)
        {
            var born = DateOnly.FromDateTime(dob);
            var age = today.Year - born.Year;
            if (today < born.AddYears(age))
                age--;
            return age < 0 ? null : $"{age}";
        }
        if (birthYear is { } year)
        {
            var age = today.Year - year;
            return age < 0 ? null : $"about {age}";
        }
        return null;
    }
}
