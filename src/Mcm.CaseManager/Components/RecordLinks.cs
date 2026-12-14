using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components;

/// <summary>Where a linked record's page is.</summary>
public static class RecordLinks
{
    public static string Href(string? kind, Guid id) => kind switch
    {
        RecordRef.Person => $"people/{id}",
        RecordRef.Inquiry => $"inquiries/{id}",
        _ => string.Empty,
    };

    public static string KindName(string? kind) => kind switch
    {
        RecordRef.Person => "person",
        RecordRef.Inquiry => "inquiry",
        RecordRef.Case => "case",
        _ => "record",
    };
}
