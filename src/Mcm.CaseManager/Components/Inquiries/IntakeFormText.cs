using System.Globalization;
using Mcm.CaseManager.Business.Inquiries;

namespace Mcm.CaseManager.Components.Inquiries;

/// <summary>An inquiry's intake form, as its page shows it: what is filled in, and what is still blank.</summary>
public static class IntakeFormText
{
    /// <param name="OnPaper">MCM's paper form asks for it, so it counts as blank until it is filled in.</param>
    public sealed record Entry(string Label, string? Value, bool OnPaper = true)
    {
        public bool IsBlank => string.IsNullOrWhiteSpace(Value);
    }

    public sealed record Section(string Title, IReadOnlyList<Entry> Entries);

    public static IReadOnlyList<Section> Sections(InquiryEdit inquiry)
    {
        ArgumentNullException.ThrowIfNull(inquiry);
        var f = inquiry.IntakeForm;
        var d = f.Details;
        return
        [
            new("Missing person",
            [
                new("Name", f.FullName),
                new("Date of birth or age", f.BirthDate is null ? inquiry.AboutAge : Date(f.BirthDate)),
                new("Sex", d.Sex),
                new("Gender identity", d.GenderIdentity),
            ]),
            new("Last seen",
            [
                new("Date of disappearance", Date(f.MissingOn)),
                new("Time last seen", string.Join(" · ", new[] { d.LastSeenAt is { } at ? InquiryText.DateTime(at) : null, d.LastSeenText }.Where(x => !string.IsNullOrWhiteSpace(x)))),
                new("Where", d.LastSeenLocation),
                new("Clothing", d.Clothing),
                new("With someone when they went missing", d.WithSomeone),
                new("Likely to be with them now", d.LikelyWithNow),
                new("High-risk activity", d.HighRiskActivity),
                new("Circumstances", d.Circumstances, OnPaper: false),
            ]),
            new("Description",
            [
                new("Height", d.Height),
                new("Weight", d.Weight),
                new("Build", d.Build, OnPaper: false),
                new("Hair", d.Hair),
                new("Eyes", d.Eyes),
                new("Complexion", d.Complexion),
                new("Race / ethnicity", d.RaceEthnicity),
                new("Tribal affiliation", d.TribalAffiliation),
                new("Dental characteristics", d.Dental),
                new("Glasses", YesNo(d.Glasses)),
                new("Contacts", YesNo(d.ContactLenses)),
                new("Braces", YesNo(d.Braces)),
                new("Retainer", YesNo(d.Retainer)),
                new("Tattoos or piercings", d.TattoosPiercings),
                new("Scars or birthmarks", d.ScarsBirthmarks),
                new("Other features", d.DistinguishingFeatures, OnPaper: false),
                new("Photo available", YesNo(d.PhotoAvailable)),
            ]),
            new("Reporting law enforcement",
            [
                new("Agency", inquiry.PoliceAgency),
                new("Case number", inquiry.PoliceCaseNumber),
                new("Officer or detective", f.OfficerName),
                new("Officer's phone", f.OfficerPhone),
                new("Agency's address", f.AgencyAddress),
                new("Additional jurisdictions", f.AdditionalJurisdictions),
                new("NCIC number", f.NcicNumber),
                new("NCMEC number", f.NcmecNumber),
            ]),
            new("Vehicle",
            [
                new("Vehicle", string.Join(' ', new[] { f.VehicleYear, f.VehicleColor, f.VehicleMake, f.VehicleModel }.Where(x => !string.IsNullOrWhiteSpace(x)))),
                new("License plate", string.Join(' ', new[] { f.VehiclePlate, f.VehiclePlateState }.Where(x => !string.IsNullOrWhiteSpace(x)))),
            ]),
            new("History",
            [
                new("Missing before", d.MissingBefore),
                new("Disability, mental health, medical", d.RiskNotes),
                new("Victim of abuse", d.AbuseHistory),
                new("Drugs or alcohol", d.DrugsAlcohol),
                new("School", d.School),
                new("Known associates", d.Associates),
                new("Associates' criminal history or gangs", d.AssociatesCriminal),
            ]),
            new("Person requesting assistance",
            [
                new("Requester's name", Join(" ", f.RequesterGivenName, f.RequesterFamilyName)),
                new("Requester's relation", f.RequesterRelation),
                new("Requester's cell phone", f.RequesterPhone),
                new("Requester's email", f.RequesterEmail),
                new("Requester's address", f.RequesterAddress),
            ]),
            new("Additional permitted contacts",
                [.. f.Contacts.Select(c => new Entry(Join(" ", c.GivenName, c.FamilyName), Join(" · ", c.Relation, c.Phone, c.Email, c.Address) is { Length: > 0 } text ? text : "—", OnPaper: false))]),
        ];
    }

    private static string Join(string separator, params string?[] parts) => string.Join(separator, parts.Where(x => !string.IsNullOrWhiteSpace(x)));

    private static string? Date(DateTime? value) => value?.ToString("M/d/yyyy", CultureInfo.InvariantCulture);

    private static string? YesNo(string? value) => string.IsNullOrEmpty(value) ? null : InquiryValues.Display(MissingPersonDetailsEdit.YesNo, value);
}
