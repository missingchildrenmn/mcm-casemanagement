using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// The intake form tab: MCM's paper intake form (CASE-1, INQ-13). An intake is a type of inquiry;
/// every inquiry has the form, filled in or not, so it can be started on the first call and
/// finished on later ones, and it is kept when the type changes (INQ-2). Nothing on it is
/// required. The age, the police agency and the police case number are the inquiry's own. Once the
/// intake is accepted the form is on the case, and doesn't change any more.
/// </summary>
[CslaImplementProperties]
public partial class IntakeFormEdit : BusinessBase<IntakeFormEdit>
{
    [Display(Name = "First name")]
    [StringLength(100)]
    public partial string? GivenName { get; set; }

    [Display(Name = "Middle name")]
    [StringLength(100)]
    public partial string? MiddleName { get; set; }

    [Display(Name = "Last name")]
    [StringLength(100)]
    public partial string? FamilyName { get; set; }

    [Display(Name = "Additional jurisdictions")]
    [StringLength(1000)]
    public partial string? AdditionalJurisdictions { get; set; }

    [Display(Name = "Officer or detective")]
    [StringLength(200)]
    public partial string? OfficerName { get; set; }

    [Display(Name = "Their phone")]
    [StringLength(100)]
    public partial string? OfficerPhone { get; set; }

    [Display(Name = "Agency's street address")]
    [StringLength(500)]
    public partial string? AgencyAddress { get; set; }

    [Display(Name = "NCIC number")]
    [StringLength(100)]
    public partial string? NcicNumber { get; set; }

    [Display(Name = "NCMEC number")]
    [StringLength(100)]
    public partial string? NcmecNumber { get; set; }

    [Display(Name = "Year")]
    [StringLength(20)]
    public partial string? VehicleYear { get; set; }

    [Display(Name = "Make")]
    [StringLength(100)]
    public partial string? VehicleMake { get; set; }

    [Display(Name = "Model")]
    [StringLength(100)]
    public partial string? VehicleModel { get; set; }

    [Display(Name = "Color")]
    [StringLength(100)]
    public partial string? VehicleColor { get; set; }

    [Display(Name = "License plate")]
    [StringLength(20)]
    public partial string? VehiclePlate { get; set; }

    [Display(Name = "Plate state")]
    [StringLength(50)]
    public partial string? VehiclePlateState { get; set; }

    [Display(Name = "First name")]
    [StringLength(100)]
    public partial string? RequesterGivenName { get; set; }

    [Display(Name = "Last name")]
    [StringLength(100)]
    public partial string? RequesterFamilyName { get; set; }

    [Display(Name = "Street address")]
    [StringLength(500)]
    public partial string? RequesterAddress { get; set; }

    [Display(Name = "Cell phone")]
    [StringLength(100)]
    public partial string? RequesterPhone { get; set; }

    [Display(Name = "Email")]
    [StringLength(200)]
    public partial string? RequesterEmail { get; set; }

    [Display(Name = "Relation to the missing person")]
    [StringLength(200)]
    public partial string? RequesterRelation { get; set; }

    [Display(Name = "Date of birth")]
    public partial DateTime? BirthDate { get; set; }

    [Display(Name = "Date of disappearance")]
    public partial DateTime? MissingOn { get; set; }

    public partial MissingPersonDetailsEdit Details { get; private set; }

    /// <summary>Additional permitted contacts.</summary>
    public partial IntakeContactList Contacts { get; private set; }

    /// <summary>The intake was accepted, so the form is on the case and can't be changed here.</summary>
    public partial bool IsLocked { get; private set; }

    /// <summary>Whether the form has a stored row; an empty form without one is never written.</summary>
    public partial bool IsStored { get; private set; }

    /// <summary>The name the form had when it was last read or saved.</summary>
    public partial string StoredName { get; private set; }

    /// <summary>The missing person's name as on the form.</summary>
    public string FullName => string.Join(' ', new[] { GivenName, MiddleName, FamilyName }
        .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));

    /// <summary>True when nothing has been entered on the form.</summary>
    public bool IsEmpty => Contacts.Count == 0 && Details.IsEmpty && ToData() with { Details = MissingPersonDetails.None } == IntakeFormData.None;

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NotInFutureRule(BirthDateProperty, "The date of birth can't be in the future."));
        BusinessRules.AddRule(new NotInFutureRule(MissingOnProperty, "The date of disappearance can't be in the future."));
    }

    [CreateChild]
    private Task CreateChild([Inject] IChildDataPortal<MissingPersonDetailsEdit> detailsPortal, [Inject] IChildDataPortal<IntakeContactList> contactsPortal)
        => LoadAsync(IntakeFormData.None, detailsPortal, contactsPortal);

    [FetchChild]
    private Task FetchChild(IntakeFormData data, bool stored,
        [Inject] IChildDataPortal<MissingPersonDetailsEdit> detailsPortal, [Inject] IChildDataPortal<IntakeContactList> contactsPortal)
    {
        LoadProperty(IsStoredProperty, stored);
        return LoadAsync(data, detailsPortal, contactsPortal);
    }

    private async Task LoadAsync(IntakeFormData data, IChildDataPortal<MissingPersonDetailsEdit> detailsPortal, IChildDataPortal<IntakeContactList> contactsPortal)
    {
        LoadProperty(GivenNameProperty, data.GivenName);
        LoadProperty(MiddleNameProperty, data.MiddleName);
        LoadProperty(FamilyNameProperty, data.FamilyName);
        LoadProperty(AdditionalJurisdictionsProperty, data.AdditionalJurisdictions);
        LoadProperty(OfficerNameProperty, data.OfficerName);
        LoadProperty(OfficerPhoneProperty, data.OfficerPhone);
        LoadProperty(AgencyAddressProperty, data.AgencyAddress);
        LoadProperty(NcicNumberProperty, data.NcicNumber);
        LoadProperty(NcmecNumberProperty, data.NcmecNumber);
        LoadProperty(VehicleYearProperty, data.VehicleYear);
        LoadProperty(VehicleMakeProperty, data.VehicleMake);
        LoadProperty(VehicleModelProperty, data.VehicleModel);
        LoadProperty(VehicleColorProperty, data.VehicleColor);
        LoadProperty(VehiclePlateProperty, data.VehiclePlate);
        LoadProperty(VehiclePlateStateProperty, data.VehiclePlateState);
        LoadProperty(RequesterGivenNameProperty, data.RequesterGivenName);
        LoadProperty(RequesterFamilyNameProperty, data.RequesterFamilyName);
        LoadProperty(RequesterAddressProperty, data.RequesterAddress);
        LoadProperty(RequesterPhoneProperty, data.RequesterPhone);
        LoadProperty(RequesterEmailProperty, data.RequesterEmail);
        LoadProperty(RequesterRelationProperty, data.RequesterRelation);
        LoadProperty(BirthDateProperty, data.BirthDate);
        LoadProperty(MissingOnProperty, data.MissingOn);
        LoadProperty(IsLockedProperty, data.Locked);
        LoadProperty(StoredNameProperty, FullName);
        LoadProperty(DetailsProperty, await detailsPortal.FetchChildAsync(data.Details));
        LoadProperty(ContactsProperty, await contactsPortal.FetchChildAsync(data.Contacts));
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private Task InsertChild(Guid inquiryId, [Inject] IInquiryDal dal) => UpdateChild(inquiryId, dal);

    [UpdateChild]
    private async Task UpdateChild(Guid inquiryId, [Inject] IInquiryDal dal)
    {
        // An untouched form isn't stored; once it has been, a cleared one is saved as cleared.
        if (!IsStored && IsEmpty)
            return;
        await dal.UpsertIntakeFormAsync(inquiryId, ToData());
        await FieldManager.UpdateChildrenAsync(inquiryId);
        LoadProperty(IsStoredProperty, true);
        LoadProperty(StoredNameProperty, FullName);
    }

    private IntakeFormData ToData() => new()
    {
        GivenName = HelpRequestEdit.Clean(ReadProperty(GivenNameProperty)),
        MiddleName = HelpRequestEdit.Clean(ReadProperty(MiddleNameProperty)),
        FamilyName = HelpRequestEdit.Clean(ReadProperty(FamilyNameProperty)),
        AdditionalJurisdictions = HelpRequestEdit.Clean(ReadProperty(AdditionalJurisdictionsProperty)),
        OfficerName = HelpRequestEdit.Clean(ReadProperty(OfficerNameProperty)),
        OfficerPhone = HelpRequestEdit.Clean(ReadProperty(OfficerPhoneProperty)),
        AgencyAddress = HelpRequestEdit.Clean(ReadProperty(AgencyAddressProperty)),
        NcicNumber = HelpRequestEdit.Clean(ReadProperty(NcicNumberProperty)),
        NcmecNumber = HelpRequestEdit.Clean(ReadProperty(NcmecNumberProperty)),
        VehicleYear = HelpRequestEdit.Clean(ReadProperty(VehicleYearProperty)),
        VehicleMake = HelpRequestEdit.Clean(ReadProperty(VehicleMakeProperty)),
        VehicleModel = HelpRequestEdit.Clean(ReadProperty(VehicleModelProperty)),
        VehicleColor = HelpRequestEdit.Clean(ReadProperty(VehicleColorProperty)),
        VehiclePlate = HelpRequestEdit.Clean(ReadProperty(VehiclePlateProperty)),
        VehiclePlateState = HelpRequestEdit.Clean(ReadProperty(VehiclePlateStateProperty)),
        RequesterGivenName = HelpRequestEdit.Clean(ReadProperty(RequesterGivenNameProperty)),
        RequesterFamilyName = HelpRequestEdit.Clean(ReadProperty(RequesterFamilyNameProperty)),
        RequesterAddress = HelpRequestEdit.Clean(ReadProperty(RequesterAddressProperty)),
        RequesterPhone = HelpRequestEdit.Clean(ReadProperty(RequesterPhoneProperty)),
        RequesterEmail = HelpRequestEdit.Clean(ReadProperty(RequesterEmailProperty)),
        RequesterRelation = HelpRequestEdit.Clean(ReadProperty(RequesterRelationProperty)),
        BirthDate = ReadProperty(BirthDateProperty)?.Date,
        MissingOn = ReadProperty(MissingOnProperty)?.Date,
        Details = ReadProperty(DetailsProperty).ToData(),
        Contacts = IntakeFormData.None.Contacts,
    };
}

/// <summary>One of the form's additional permitted contacts.</summary>
[CslaImplementProperties]
public partial class IntakeContactEdit : BusinessBase<IntakeContactEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "First name")]
    [StringLength(100)]
    public partial string? GivenName { get; set; }

    [Display(Name = "Last name")]
    [StringLength(100)]
    public partial string? FamilyName { get; set; }

    [Display(Name = "Street address")]
    [StringLength(500)]
    public partial string? Address { get; set; }

    [Display(Name = "Cell phone")]
    [StringLength(100)]
    public partial string? Phone { get; set; }

    [Display(Name = "Email")]
    [StringLength(200)]
    public partial string? Email { get; set; }

    [Display(Name = "Relation to the missing person")]
    [StringLength(200)]
    public partial string? Relation { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NamedRule(GivenNameProperty, FamilyNameProperty));
        BusinessRules.AddRule(new Csla.Rules.CommonRules.Dependency(FamilyNameProperty, GivenNameProperty));
    }

    private sealed class NamedRule : BusinessRule
    {
        public NamedRule(Csla.Core.IPropertyInfo given, Csla.Core.IPropertyInfo family)
            : base(given)
        {
            InputProperties.Add(given);
            InputProperties.Add(family);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues.Values.All(v => string.IsNullOrWhiteSpace(v as string)))
                context.AddErrorResult("Give the permitted contact's name, or remove them.");
        }
    }

    [CreateChild]
    private async Task CreateChild()
    {
        LoadProperty(GivenNameProperty, null);
        LoadProperty(FamilyNameProperty, null);
        LoadProperty(AddressProperty, null);
        LoadProperty(PhoneProperty, null);
        LoadProperty(EmailProperty, null);
        LoadProperty(RelationProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [FetchChild]
    private async Task FetchChild(IntakeContactData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(GivenNameProperty, data.GivenName);
        LoadProperty(FamilyNameProperty, data.FamilyName);
        LoadProperty(AddressProperty, data.Address);
        LoadProperty(PhoneProperty, data.Phone);
        LoadProperty(EmailProperty, data.Email);
        LoadProperty(RelationProperty, data.Relation);
        await BusinessRules.CheckRulesAsync();
    }

    [InsertChild]
    private async Task InsertChild(Guid inquiryId, [Inject] IInquiryDal dal)
        => LoadProperty(IdProperty, await dal.InsertIntakeContactAsync(inquiryId, ToData()));

    [UpdateChild]
    private Task UpdateChild(Guid inquiryId, [Inject] IInquiryDal dal) => dal.UpdateIntakeContactAsync(inquiryId, ToData());

    [DeleteSelfChild]
    private Task DeleteSelfChild(Guid inquiryId, [Inject] IInquiryDal dal) => dal.DeleteIntakeContactAsync(inquiryId, ReadProperty(IdProperty));

    private IntakeContactData ToData() => new(ReadProperty(IdProperty), ReadProperty(GivenNameProperty), ReadProperty(FamilyNameProperty),
        ReadProperty(AddressProperty), ReadProperty(PhoneProperty), ReadProperty(EmailProperty), ReadProperty(RelationProperty));
}

/// <summary>The form's additional permitted contacts, saved with it.</summary>
public partial class IntakeContactList : BusinessListBase<IntakeContactList, IntakeContactEdit>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<IntakeContactData> rows, [Inject] IChildDataPortal<IntakeContactEdit> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
    }
}
