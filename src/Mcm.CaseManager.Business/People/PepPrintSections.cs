using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

/// <summary>The sections a Director may choose to print from the consolidated file (PEP-15).</summary>
public static class PepPrintSections
{
    public const string Summary = "summary";
    public const string Highlights = "highlights";
    public const string Identity = "identity";
    public const string Records = "records";
    public const string Notes = "notes";

    /// <summary>Every section, in the order printed, with its heading.</summary>
    public static readonly IReadOnlyList<(string Key, string Heading)> All =
    [
        (Summary, "Summary"),
        (Highlights, "Highlights"),
        (PepItemKinds.Participation, "Their part in cases"),
        (PepItemKinds.Finding, "Background findings"),
        (PepItemKinds.Inquiry, "Inquiries and tips (as caller or subject)"),
        (PepItemKinds.Activity, "Activities (as interpreter or agency contact)"),
        (PepItemKinds.Document, "Documents linked to them"),
        (Identity, "Names, contact details and vehicles"),
        (Records, "Outside records"),
        (Notes, "Notes and documents"),
    ];

    /// <summary>The known sections named in a comma-separated list, in printing order; unknown names are ignored.</summary>
    public static IReadOnlyList<string> Parse(string? list)
    {
        var named = (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        return [.. All.Select(s => s.Key).Where(named.Contains)];
    }

    /// <summary>Whether the chosen sections print the item: in its own section, or as a highlight.</summary>
    public static bool Shows(IReadOnlyList<string> sections, PepItemData item)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(item);
        return sections.Contains(item.Kind) || (item.HighlightId is not null && sections.Contains(Highlights));
    }

    public static bool Shows(IReadOnlyList<string> sections, PepItemInfo item)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(item);
        return sections.Contains(item.Kind) || (item.IsHighlight && sections.Contains(Highlights));
    }
}