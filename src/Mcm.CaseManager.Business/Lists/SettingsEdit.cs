using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>The Administrator's settings: the largest upload (DOC-9) and the training reminder period (TEAM-15).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class SettingsEdit : BusinessBase<SettingsEdit>
{
    [Display(Name = "Largest file accepted (MB)")]
    public partial int MaxUploadMegabytes { get; set; }

    [Display(Name = "Certification reminders (days before expiry)")]
    public partial int TrainingReminderDays { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new MinValue<int>(MaxUploadMegabytesProperty, 1) { MessageText = "Use 1 MB or more." });
        BusinessRules.AddRule(new MaxValue<int>(MaxUploadMegabytesProperty, 2048) { MessageText = "Use 2048 MB or less." });
        BusinessRules.AddRule(new MinValue<int>(TrainingReminderDaysProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new MaxValue<int>(TrainingReminderDaysProperty, 365) { MessageText = "Use 365 days or less." });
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
        }
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ISettingsDal dal)
        => await dal.UpdateAsync(new SettingsData(ReadProperty(MaxUploadMegabytesProperty), ReadProperty(TrainingReminderDaysProperty)));
}
