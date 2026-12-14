using System.Globalization;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components.Inquiries;

/// <summary>How inquiry and activity values are shown.</summary>
public static class InquiryText
{
    /// <summary>A date and time in Minnesota, for example 3/7/2026 2:05 PM.</summary>
    public static string DateTime(DateTimeOffset value)
        => McmTime.ToLocal(value).ToString("M/d/yyyy h:mm tt", CultureInfo.InvariantCulture);

    public static string OrDash(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    public static string Duration(int? minutes) => minutes switch
    {
        null => "—",
        < 60 => $"{minutes} min",
        _ when minutes % 60 == 0 => $"{minutes / 60} h",
        _ => $"{minutes / 60} h {minutes % 60} min",
    };

    /// <summary>The first part of a long text, for lists.</summary>
    public static string Excerpt(string? value, int length = 140)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "—";
        var text = value.ReplaceLineEndings(" ").Trim();
        return text.Length <= length ? text : string.Concat(text.AsSpan(0, length).TrimEnd(), "…");
    }
}
