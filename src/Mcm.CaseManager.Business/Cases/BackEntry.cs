using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Cases;

/// <summary>
/// A past case entered from MCM's paper files (HIST-1): its paper number (or none, to be numbered
/// from the day it opened), the day it opened, its category and key dates. It opens marked as
/// back-entered; people, files (HIST-2) and the rest are added on the case as usual, and closing it
/// asks for the day it closed.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class BackEnteredCaseEdit : BusinessBase<BackEnteredCaseEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Case number on the paper file")]
    [StringLength(20)]
    public partial string? Number { get; set; }

    [Display(Name = "Opened on")]
    public partial DateTime? OpenedOn { get; set; }

    [Display(Name = "Case category")]
    public partial Guid? OpeningCategoryId { get; set; }

    [Display(Name = "Missing since")]
    public partial DateTime? MissingSince { get; set; }

    [Display(Name = "Reported to police on")]
    public partial DateTime? ReportedOn { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(OpenedOnProperty) { MessageText = "Give the day the case opened." });
        BusinessRules.AddRule(new NotInFutureRule(OpenedOnProperty, "The day the case opened can't be in the future."));
        BusinessRules.AddRule(new Required(OpeningCategoryIdProperty) { MessageText = "Choose the case's category (CASE-12)." });
        BusinessRules.AddRule(new NotInFutureRule(MissingSinceProperty, "A key date can't be in the future."));
        BusinessRules.AddRule(new NotInFutureRule(ReportedOnProperty, "A key date can't be in the future."));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(BackEnteredCaseEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Director));
        BusinessRules.AddRule(typeof(BackEnteredCaseEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Director));
    }

    [Create]
    private async Task Create()
    {
        LoadProperty(NumberProperty, null);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IBackEntryDal dal)
    {
        var result = await dal.EnterCaseAsync(new BackEnteredCaseData(
            HelpRequestEdit.Clean(ReadProperty(NumberProperty)),
            DateOnly.FromDateTime(ReadProperty(OpenedOnProperty) ?? throw new ChangeRefusedException("Give the day the case opened.")),
            ReadProperty(OpeningCategoryIdProperty) ?? Guid.Empty,
            ReadProperty(MissingSinceProperty) is { } missing ? DateOnly.FromDateTime(missing) : null,
            ReadProperty(ReportedOnProperty) is { } reported ? DateOnly.FromDateTime(reported) : null));
        LoadProperty(IdProperty, result.Id);
        LoadProperty(NumberProperty, result.Number);
    }
}
