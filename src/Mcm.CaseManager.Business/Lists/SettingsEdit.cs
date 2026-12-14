using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>
/// The Administrator's settings: the largest upload (DOC-9), the reminder period for
/// certifications and screenings (TEAM-15, TEAM-20) and the expected number of references (TEAM-23).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class SettingsEdit : BusinessBase<SettingsEdit>
{
    [Display(Name = "Largest file accepted (MB)")]
    public partial int MaxUploadMegabytes { get; set; }

    [Display(Name = "Certification and screening reminders (days before expiry)")]
    public partial int TrainingReminderDays { get; set; }

    [Display(Name = "References expected for each team member")]
    public partial int ExpectedReferences { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new MinValue<int>(MaxUploadMegabytesProperty, 1) { MessageText = "Use 1 MB or more." });
        BusinessRules.AddRule(new MaxValue<int>(MaxUploadMegabytesProperty, 2048) { MessageText = "Use 2048 MB or less." });
        BusinessRules.AddRule(new MinValue<int>(TrainingReminderDaysProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new MaxValue<int>(TrainingReminderDaysProperty, 365) { MessageText = "Use 365 days or less." });
        BusinessRules.AddRule(new MinValue<int>(ExpectedReferencesProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new MaxValue<int>(ExpectedReferencesProperty, 10) { MessageText = "Use 10 or fewer." });
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(SettingsEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(SettingsEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    [Fetch]
    private async Task Fetch([Inject] ISettingsDal dal)
    {
        var data = await dal.GetAsync();
        using (BypassPropertyChecks)
        {
            MaxUploadMegabytes = data.MaxUploadMegabytes;
            TrainingReminderDays = data.TrainingReminderDays;
            ExpectedReferences = data.ExpectedReferences;
        }
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ISettingsDal dal)
        => await dal.UpdateAsync(new SettingsData(ReadProperty(MaxUploadMegabytesProperty), ReadProperty(TrainingReminderDaysProperty), ReadProperty(ExpectedReferencesProperty)));
}
