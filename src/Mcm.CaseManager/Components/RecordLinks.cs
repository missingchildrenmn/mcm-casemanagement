using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components;

/// <summary>Where a linked record's page is.</summary>
public static class RecordLinks
{
    public static string Href(string? kind, Guid id) => kind switch
    {
        RecordRef.Person => $"people/{id}",
        RecordRef.Inquiry => $"inquiries/{id}",
        RecordRef.Case => $"cases/{id}",
        RecordRef.Training or RecordRef.Screening or RecordRef.Reference or RecordRef.Incident => $"team-records/{kind}/{id}",
        RecordRef.Consent => $"consents/{id}",
        RecordRef.Publicity => $"publicity/{id}",
        RecordRef.Finding => $"findings/{id}",
        RecordRef.PepRecord => $"pep-records/{id}",
        RecordRef.PepNote => $"pep-notes/{id}",
        _ => string.Empty,
    };

    public static string KindName(string? kind) => kind switch
    {
        RecordRef.Person => "person",
        RecordRef.Inquiry => "inquiry",
        RecordRef.Case => "case",
        RecordRef.Training => "training",
        RecordRef.Screening => "screening",
        RecordRef.Reference => "reference",
        RecordRef.Incident => "incident or reprimand",
        RecordRef.Consent => "consent form",
        RecordRef.Publicity => "publicity",
        RecordRef.Finding => "background finding",
        RecordRef.PepRecord => "outside record",
        RecordRef.PepNote => "PEP file note",
        _ => "record",
    };
}
