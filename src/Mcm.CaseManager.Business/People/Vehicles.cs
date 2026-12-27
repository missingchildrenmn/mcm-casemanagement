using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.People;

// Vehicles on a person (LINK-1), used by the cross-case match check. Client data: seen and
// changed like the person's other names (checked again in SQL).

/// <summary>A vehicle as the person page lists it.</summary>
[CslaImplementProperties]
public partial class VehicleInfo : ReadOnlyBase<VehicleInfo>
{
    public partial Guid Id { get; private set; }
    public partial string? Make { get; private set; }
    public partial string? Model { get; private set; }
    public partial string? Color { get; private set; }
    public partial string? Plate { get; private set; }
    public partial string? PlateState { get; private set; }
    public partial string? Year { get; private set; }

    public string Description => VehicleText.Describe(Year, Color, Make, Model);

    [FetchChild]
    private void FetchChild(VehicleSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(MakeProperty, data.Make);
        LoadProperty(ModelProperty, data.Model);
        LoadProperty(ColorProperty, data.Color);
        LoadProperty(PlateProperty, data.Plate);
        LoadProperty(PlateStateProperty, data.PlateState);
        LoadProperty(YearProperty, data.Year);
    }
}

public static class VehicleText
{
    public static string Describe(string? year, string? color, string? make, string? model)
    {
        var text = string.Join(' ', new[] { year, color, make, model }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return text.Length == 0 ? "Vehicle" : text;
    }
}

public partial class VehicleList : ReadOnlyListBase<VehicleList, VehicleInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<VehicleSummaryData> rows, [Inject] IChildDataPortal<VehicleInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A person's vehicles, for the person page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class PersonVehicles : ReadOnlyBase<PersonVehicles>
{
    public partial Guid PersonId { get; private set; }
    public partial bool CanEdit { get; private set; }
    public partial VehicleList Vehicles { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(PersonVehicles), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));

    [Fetch]
    private async Task Fetch(Guid personId, [Inject] IVehicleDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions,
        [Inject] IChildDataPortal<VehicleList> listPortal)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.ListAsync(personId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "vehicles"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This person doesn't exist, or you can't see their vehicles.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(CanEditProperty, data.CanEdit);
        LoadProperty(VehiclesProperty, await listPortal.FetchChildAsync(data.Vehicles));
        if (data.Vehicles.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId], Detail: "vehicles"));
        await session.CommitAsync();
    }
}

/// <summary>Records, changes or removes a vehicle on a person (LINK-1).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class VehicleEdit : BusinessBase<VehicleEdit>
{
    public partial Guid Id { get; private set; }
    public partial Guid PersonId { get; private set; }
    public partial string PersonName { get; private set; }

    [Display(Name = "Year")]
    [StringLength(20)]
    public partial string? Year { get; set; }

    [Display(Name = "Make")]
    [StringLength(100)]
    public partial string? Make { get; set; }

    [Display(Name = "Model")]
    [StringLength(100)]
    public partial string? Model { get; set; }

    [Display(Name = "Color")]
    [StringLength(100)]
    public partial string? Color { get; set; }

    [Display(Name = "Plate")]
    [StringLength(20)]
    public partial string? Plate { get; set; }

    [Display(Name = "Plate state")]
    [StringLength(50)]
    public partial string? PlateState { get; set; }

    [Display(Name = "Notes")]
    [StringLength(2000)]
    public partial string? Notes { get; set; }

    public partial bool CanChange { get; private set; }
    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new DescribedRule(PlateProperty, MakeProperty, ModelProperty));
        BusinessRules.AddRule(new Dependency(MakeProperty, PlateProperty));
        BusinessRules.AddRule(new Dependency(ModelProperty, PlateProperty));
    }

    /// <summary>A vehicle is described by at least its make, model or plate.</summary>
    private sealed class DescribedRule : BusinessRule
    {
        public DescribedRule(Csla.Core.IPropertyInfo plate, Csla.Core.IPropertyInfo make, Csla.Core.IPropertyInfo model)
            : base(plate)
        {
            InputProperties.Add(plate);
            InputProperties.Add(make);
            InputProperties.Add(model);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues.Values.All(v => string.IsNullOrWhiteSpace(v as string)))
                context.AddErrorResult("Give the make, the model or the plate.");
        }
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(VehicleEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(VehicleEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(VehicleEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(VehicleEdit), new IsInRole(AuthorizationActions.DeleteObject, McmRoles.RecordRoles));
    }

    [Create]
    private async Task Create(Guid personId, [Inject] IVehicleDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var name = await dal.GetPersonNameForAddAsync(personId);
        if (name is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "person", RecordIds: [personId], Detail: "add vehicle"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This person doesn't exist, or you can't change their record.");
        }
        LoadProperty(PersonIdProperty, personId);
        LoadProperty(PersonNameProperty, name);
        LoadProperty(MakeProperty, null);
        LoadProperty(ModelProperty, null);
        LoadProperty(ColorProperty, null);
        LoadProperty(PlateProperty, null);
        LoadProperty(PlateStateProperty, null);
        LoadProperty(YearProperty, null);
        LoadProperty(NotesProperty, null);
        LoadProperty(CanChangeProperty, true);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [personId], Detail: "add vehicle"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid vehicleId, [Inject] IVehicleDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(vehicleId);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.AccessDenied, RecordType: "vehicle", RecordIds: [vehicleId]));
            await session.CommitAsync();
            throw new RecordNotFoundException("That vehicle doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(MakeProperty, data.Make);
        LoadProperty(ModelProperty, data.Model);
        LoadProperty(ColorProperty, data.Color);
        LoadProperty(PlateProperty, data.Plate);
        LoadProperty(PlateStateProperty, data.PlateState);
        LoadProperty(YearProperty, data.Year);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(CanChangeProperty, data.CanEdit);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person", RecordIds: [data.PersonId], Detail: "vehicle"));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IVehicleDal dal)
    {
        var (id, version) = await dal.AddAsync(ToUpdate());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IVehicleDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToUpdate()));

    [DeleteSelf]
    private async Task DeleteSelf([Inject] IVehicleDal dal)
    {
        await dal.DeleteAsync(ReadProperty(PersonIdProperty), ReadProperty(IdProperty), ReadProperty(VersionProperty));
        MarkNew();
    }

    private VehicleUpdate ToUpdate() => new(
        ReadProperty(IdProperty), ReadProperty(PersonIdProperty), ReadProperty(MakeProperty), ReadProperty(ModelProperty),
        ReadProperty(ColorProperty), ReadProperty(PlateProperty), ReadProperty(PlateStateProperty), ReadProperty(NotesProperty),
        ReadProperty(VersionProperty), ReadProperty(YearProperty));
}
