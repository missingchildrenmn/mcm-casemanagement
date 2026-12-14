using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>
/// The Administrator's settings: the largest upload (DOC-9), the reminder period for
/// certifications and screenings (TEAM-15, TEAM-20), the expected number of references (TEAM-23)
/// how long access codes last (ADM-6), the smallest count reports show (RPT-5) and the value of
/// an hour of volunteer time (VOL-6).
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

    [Display(Name = "Access codes last (days)")]
    public partial int AccessCodeDays { get; set; }

    [Display(Name = "Accounts in MCM's Microsoft 365 organization skip the app's second factor")]
    public partial bool SkipSecondFactorForMcmTenant { get; set; }

    [Display(Name = "Closing a case needs a Director's approval")]
    public partial bool ClosureNeedsApproval { get; set; }

    [Display(Name = "Smallest count shown in reports")]
    public partial int ReportMinCount { get; set; }

    /// <summary>VOL-6: dollars; empty when MCM doesn't value volunteer time.</summary>
    [Display(Name = "Value of an hour of volunteer time ($)")]
    public partial decimal? VolunteerHourValue { get; set; }

    [Display(Name = "Email people when they have new alerts")]
    public partial bool MailAlerts { get; set; }

    [Display(Name = "Email people when tasks are due and certifications need renewing")]
    public partial bool MailTaskReminders { get; set; }

    [Display(Name = "Email a monthly \"log your hours\" reminder")]
    public partial bool MailHoursReminder { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new MinValue<int>(MaxUploadMegabytesProperty, 1) { MessageText = "Use 1 MB or more." });
        BusinessRules.AddRule(new MaxValue<int>(MaxUploadMegabytesProperty, 2048) { MessageText = "Use 2048 MB or less." });
        BusinessRules.AddRule(new MinValue<int>(TrainingReminderDaysProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new MaxValue<int>(TrainingReminderDaysProperty, 365) { MessageText = "Use 365 days or less." });
        BusinessRules.AddRule(new MinValue<int>(ExpectedReferencesProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new MaxValue<int>(ExpectedReferencesProperty, 10) { MessageText = "Use 10 or fewer." });
        BusinessRules.AddRule(new MinValue<int>(AccessCodeDaysProperty, 1) { MessageText = "Use 1 day or more." });
        BusinessRules.AddRule(new MaxValue<int>(AccessCodeDaysProperty, 30) { MessageText = "Use 30 days or less." });
        BusinessRules.AddRule(new MinValue<int>(ReportMinCountProperty, 2) { MessageText = "Use 2 or more." });
        BusinessRules.AddRule(new MaxValue<int>(ReportMinCountProperty, 10) { MessageText = "Use 10 or less." });
        BusinessRules.AddRule(new HourValueRule(VolunteerHourValueProperty));
    }

    /// <summary>Empty, or dollars and cents above 0 and at most 1000.</summary>
    private sealed class HourValueRule : BusinessRule
    {
        public HourValueRule(Csla.Core.IPropertyInfo primary) : base(primary) => InputProperties.Add(primary);

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is decimal v && (v <= 0 || v > 1000m || decimal.Round(v, 2) != v))
                context.AddErrorResult("Enter dollars and cents above 0 and at most 1000, such as 33.49, or leave it empty.");
        }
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
            AccessCodeDays = data.AccessCodeDays;
            SkipSecondFactorForMcmTenant = data.SkipSecondFactorForMcmTenant;
            ClosureNeedsApproval = data.ClosureNeedsApproval;
            ReportMinCount = data.ReportMinCount;
            VolunteerHourValue = data.VolunteerHourValue;
            MailAlerts = data.MailAlerts;
            MailTaskReminders = data.MailTaskReminders;
            MailHoursReminder = data.MailHoursReminder;
        }
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] ISettingsDal dal)
        => await dal.UpdateAsync(new SettingsData(ReadProperty(MaxUploadMegabytesProperty), ReadProperty(TrainingReminderDaysProperty), ReadProperty(ExpectedReferencesProperty), ReadProperty(AccessCodeDaysProperty), ReadProperty(SkipSecondFactorForMcmTenantProperty),
            ReadProperty(ClosureNeedsApprovalProperty), ReadProperty(ReportMinCountProperty), ReadProperty(VolunteerHourValueProperty),
            ReadProperty(MailAlertsProperty), ReadProperty(MailTaskRemindersProperty), ReadProperty(MailHoursReminderProperty)));
}
