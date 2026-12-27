using System.ComponentModel.DataAnnotations;
using Csla;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// The description, history and last-seen part of MCM's intake form (CASE-1), shared by an
/// inquiry's intake form and a case's missing-person profile (CASE-5), which save it with
/// themselves. Everything is optional, and as reported.
/// </summary>
[CslaImplementProperties]
public partial class MissingPersonDetailsEdit : BusinessBase<MissingPersonDetailsEdit>
{
    public static readonly IReadOnlyList<(string Value, string Display)> YesNo =
    [
        ("yes", "Yes"),
        ("no", "No"),
        ("unknown", "They don't know"),
    ];

    [Display(Name = "Last seen, date and time")]
    public partial DateTimeOffset? LastSeenAt { get; set; }

    [Display(Name = "Sex")]
    [StringLength(200)]
    public partial string? Sex { get; set; }

    [Display(Name = "Gender identity")]
    [StringLength(200)]
    public partial string? GenderIdentity { get; set; }

    [Display(Name = "Complexion")]
    [StringLength(200)]
    public partial string? Complexion { get; set; }

    [Display(Name = "Race / ethnicity")]
    [StringLength(200)]
    public partial string? RaceEthnicity { get; set; }

    [Display(Name = "Tribal affiliation")]
    [StringLength(200)]
    public partial string? TribalAffiliation { get; set; }

    [Display(Name = "Height")]
    [StringLength(200)]
    public partial string? Height { get; set; }

    [Display(Name = "Weight")]
    [StringLength(200)]
    public partial string? Weight { get; set; }

    [Display(Name = "Build")]
    [StringLength(200)]
    public partial string? Build { get; set; }

    [Display(Name = "Hair")]
    [StringLength(200)]
    public partial string? Hair { get; set; }

    [Display(Name = "Eyes")]
    [StringLength(200)]
    public partial string? Eyes { get; set; }

    [Display(Name = "Time last seen, as given")]
    [StringLength(200)]
    public partial string? LastSeenText { get; set; }

    [Display(Name = "Glasses")]
    public partial string? Glasses { get; set; }

    [Display(Name = "Contacts")]
    public partial string? ContactLenses { get; set; }

    [Display(Name = "Braces")]
    public partial string? Braces { get; set; }

    [Display(Name = "Retainer")]
    public partial string? Retainer { get; set; }

    [Display(Name = "Is there a photo available?")]
    public partial string? PhotoAvailable { get; set; }

    [Display(Name = "Dental characteristics")]
    [StringLength(4000)]
    public partial string? Dental { get; set; }

    [Display(Name = "Tattoos or piercings")]
    [StringLength(4000)]
    public partial string? TattoosPiercings { get; set; }

    [Display(Name = "Scars or birthmarks")]
    [StringLength(4000)]
    public partial string? ScarsBirthmarks { get; set; }

    [Display(Name = "Other distinguishing features")]
    [StringLength(4000)]
    public partial string? DistinguishingFeatures { get; set; }

    [Display(Name = "Clothing worn when last seen")]
    [StringLength(4000)]
    public partial string? Clothing { get; set; }

    [Display(Name = "Last seen where")]
    [StringLength(4000)]
    public partial string? LastSeenLocation { get; set; }

    [Display(Name = "With someone when they went missing?")]
    [StringLength(4000)]
    public partial string? WithSomeone { get; set; }

    [Display(Name = "Likely to be with them now?")]
    [StringLength(4000)]
    public partial string? LikelyWithNow { get; set; }

    [Display(Name = "Involved in high-risk activity?")]
    [StringLength(4000)]
    public partial string? HighRiskActivity { get; set; }

    [Display(Name = "Missing before?")]
    [StringLength(4000)]
    public partial string? MissingBefore { get; set; }

    [Display(Name = "Disability, mental health, medical and other risks")]
    [StringLength(4000)]
    public partial string? RiskNotes { get; set; }

    [Display(Name = "Ever a victim of abuse (mental, physical, sexual)?")]
    [StringLength(4000)]
    public partial string? AbuseHistory { get; set; }

    [Display(Name = "Street drugs or alcohol?")]
    [StringLength(4000)]
    public partial string? DrugsAlcohol { get; set; }

    [Display(Name = "School")]
    [StringLength(4000)]
    public partial string? School { get; set; }

    [Display(Name = "Known associates")]
    [StringLength(4000)]
    public partial string? Associates { get; set; }

    [Display(Name = "Associates' criminal history or gang involvement")]
    [StringLength(4000)]
    public partial string? AssociatesCriminal { get; set; }

    [Display(Name = "Circumstances")]
    [StringLength(20000)]
    public partial string? Circumstances { get; set; }

    /// <summary>True when nothing has been entered.</summary>
    public bool IsEmpty => ToData() == MissingPersonDetails.None;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NotInFutureRule(LastSeenAtProperty, "The last-seen time can't be in the future."));
        foreach (var yesNo in new Csla.Core.IPropertyInfo[] { GlassesProperty, ContactLensesProperty, BracesProperty, RetainerProperty, PhotoAvailableProperty })
            BusinessRules.AddRule(new OneOfRule(yesNo, YesNo, allowEmpty: true, "Choose yes, no or that they don't know."));
    }

    [CreateChild]
    private Task CreateChild() => FetchChild(MissingPersonDetails.None);

    [FetchChild]
    private async Task FetchChild(MissingPersonDetails data)
    {
        LoadProperty(LastSeenAtProperty, data.LastSeenAt);
        LoadProperty(SexProperty, data.Sex);
        LoadProperty(GenderIdentityProperty, data.GenderIdentity);
        LoadProperty(ComplexionProperty, data.Complexion);
        LoadProperty(RaceEthnicityProperty, data.RaceEthnicity);
        LoadProperty(TribalAffiliationProperty, data.TribalAffiliation);
        LoadProperty(HeightProperty, data.Height);
        LoadProperty(WeightProperty, data.Weight);
        LoadProperty(BuildProperty, data.Build);
        LoadProperty(HairProperty, data.Hair);
        LoadProperty(EyesProperty, data.Eyes);
        LoadProperty(LastSeenTextProperty, data.LastSeenText);
        LoadProperty(GlassesProperty, data.Glasses);
        LoadProperty(ContactLensesProperty, data.ContactLenses);
        LoadProperty(BracesProperty, data.Braces);
        LoadProperty(RetainerProperty, data.Retainer);
        LoadProperty(PhotoAvailableProperty, data.PhotoAvailable);
        LoadProperty(DentalProperty, data.Dental);
        LoadProperty(TattoosPiercingsProperty, data.TattoosPiercings);
        LoadProperty(ScarsBirthmarksProperty, data.ScarsBirthmarks);
        LoadProperty(DistinguishingFeaturesProperty, data.DistinguishingFeatures);
        LoadProperty(ClothingProperty, data.Clothing);
        LoadProperty(LastSeenLocationProperty, data.LastSeenLocation);
        LoadProperty(WithSomeoneProperty, data.WithSomeone);
        LoadProperty(LikelyWithNowProperty, data.LikelyWithNow);
        LoadProperty(HighRiskActivityProperty, data.HighRiskActivity);
        LoadProperty(MissingBeforeProperty, data.MissingBefore);
        LoadProperty(RiskNotesProperty, data.RiskNotes);
        LoadProperty(AbuseHistoryProperty, data.AbuseHistory);
        LoadProperty(DrugsAlcoholProperty, data.DrugsAlcohol);
        LoadProperty(SchoolProperty, data.School);
        LoadProperty(AssociatesProperty, data.Associates);
        LoadProperty(AssociatesCriminalProperty, data.AssociatesCriminal);
        LoadProperty(CircumstancesProperty, data.Circumstances);
        await BusinessRules.CheckRulesAsync();
    }

    // The form or the profile it belongs to stores it, in its own row.
    [InsertChild]
    private void InsertChild(Guid ownerId)
    {
    }

    [UpdateChild]
    private void UpdateChild(Guid ownerId)
    {
    }

    internal MissingPersonDetails ToData() => new()
    {
        LastSeenAt = ReadProperty(LastSeenAtProperty),
        Sex = HelpRequestEdit.Clean(ReadProperty(SexProperty)),
        GenderIdentity = HelpRequestEdit.Clean(ReadProperty(GenderIdentityProperty)),
        Complexion = HelpRequestEdit.Clean(ReadProperty(ComplexionProperty)),
        RaceEthnicity = HelpRequestEdit.Clean(ReadProperty(RaceEthnicityProperty)),
        TribalAffiliation = HelpRequestEdit.Clean(ReadProperty(TribalAffiliationProperty)),
        Height = HelpRequestEdit.Clean(ReadProperty(HeightProperty)),
        Weight = HelpRequestEdit.Clean(ReadProperty(WeightProperty)),
        Build = HelpRequestEdit.Clean(ReadProperty(BuildProperty)),
        Hair = HelpRequestEdit.Clean(ReadProperty(HairProperty)),
        Eyes = HelpRequestEdit.Clean(ReadProperty(EyesProperty)),
        LastSeenText = HelpRequestEdit.Clean(ReadProperty(LastSeenTextProperty)),
        Glasses = HelpRequestEdit.Clean(ReadProperty(GlassesProperty)),
        ContactLenses = HelpRequestEdit.Clean(ReadProperty(ContactLensesProperty)),
        Braces = HelpRequestEdit.Clean(ReadProperty(BracesProperty)),
        Retainer = HelpRequestEdit.Clean(ReadProperty(RetainerProperty)),
        PhotoAvailable = HelpRequestEdit.Clean(ReadProperty(PhotoAvailableProperty)),
        Dental = HelpRequestEdit.Clean(ReadProperty(DentalProperty)),
        TattoosPiercings = HelpRequestEdit.Clean(ReadProperty(TattoosPiercingsProperty)),
        ScarsBirthmarks = HelpRequestEdit.Clean(ReadProperty(ScarsBirthmarksProperty)),
        DistinguishingFeatures = HelpRequestEdit.Clean(ReadProperty(DistinguishingFeaturesProperty)),
        Clothing = HelpRequestEdit.Clean(ReadProperty(ClothingProperty)),
        LastSeenLocation = HelpRequestEdit.Clean(ReadProperty(LastSeenLocationProperty)),
        WithSomeone = HelpRequestEdit.Clean(ReadProperty(WithSomeoneProperty)),
        LikelyWithNow = HelpRequestEdit.Clean(ReadProperty(LikelyWithNowProperty)),
        HighRiskActivity = HelpRequestEdit.Clean(ReadProperty(HighRiskActivityProperty)),
        MissingBefore = HelpRequestEdit.Clean(ReadProperty(MissingBeforeProperty)),
        RiskNotes = HelpRequestEdit.Clean(ReadProperty(RiskNotesProperty)),
        AbuseHistory = HelpRequestEdit.Clean(ReadProperty(AbuseHistoryProperty)),
        DrugsAlcohol = HelpRequestEdit.Clean(ReadProperty(DrugsAlcoholProperty)),
        School = HelpRequestEdit.Clean(ReadProperty(SchoolProperty)),
        Associates = HelpRequestEdit.Clean(ReadProperty(AssociatesProperty)),
        AssociatesCriminal = HelpRequestEdit.Clean(ReadProperty(AssociatesCriminalProperty)),
        Circumstances = HelpRequestEdit.Clean(ReadProperty(CircumstancesProperty)),
    };
}
