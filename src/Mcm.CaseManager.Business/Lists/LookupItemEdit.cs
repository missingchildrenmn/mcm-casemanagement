using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Lists;

/// <summary>
/// One entry of an Administrator-maintained lookup list (ADM-1): a name, a definition shown
/// to users where the list has one (CASE-22), a sort order and a retired flag. Entries are
/// retired, never deleted (CASE-17).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class LookupItemEdit : BusinessBase<LookupItemEdit>
{
    /// <summary>The list, as stored (see <see cref="LookupLists"/>).</summary>
    public partial string List { get; private set; }

    public partial Guid Id { get; private set; }

    [Display(Name = "Name")]
    [StringLength(100)]
    public partial string Name { get; set; }

    [Display(Name = "Definition")]
    [StringLength(1000)]
    public partial string? Definition { get; set; }

    [Display(Name = "Order in the list")]
    public partial int SortOrder { get; set; }

    [Display(Name = "Retired (no longer offered)")]
    public partial bool Retired { get; set; }

    /// <summary>A fixed code some entries carry (an inquiry type's tab).</summary>
    public partial string? Code { get; private set; }

    public partial long Version { get; private set; }

    /// <summary>
    /// Positions only: holding it puts a person in the team directory and protects their client
    /// history (TEAM-1, TEAM-8).
    /// </summary>
    [Display(Name = "Team position (listed in the team directory; protects their client history)")]
    public partial bool IsTeam { get; set; }

    public bool HasDefinition => LookupLists.HasDefinition(List);

    public bool HasTeamFlag => List == LookupLists.AffiliationTypes;

    /// <summary>Trainings only: training or certification (TEAM-13).</summary>
    [Display(Name = "Kind")]
    public partial string? TrainingKind { get; set; }

    /// <summary>Trainings and screenings: how long it stays valid, which sets the expiry date by default.</summary>
    [Display(Name = "Standard validity (months)")]
    public partial int? ValidityMonths { get; set; }

    /// <summary>Screenings only: every team member is expected to have it (TEAM-20).</summary>
    [Display(Name = "Every team member needs it (flagged as missing otherwise)")]
    public partial bool Required { get; set; }

    /// <summary>Activity and publicity types: the service needing signed consent it belongs to (CASE-27), as a Guid string.</summary>
    [Display(Name = "Needs signed consent for")]
    public partial string? ConsentServiceId { get; set; }

    public bool HasConsentService => LookupLists.HasConsentService(List);

    public bool HasTrainingFields => List == LookupLists.TrainingTypes;

    public bool HasValidity => LookupLists.HasValidity(List);

    public bool HasRequiredFlag => List == LookupLists.ScreeningTypes;

    /// <summary>Task templates only: the change in the case's status that creates the task (CASE-10).</summary>
    [Display(Name = "Create the task when the case")]
    public partial string? TaskEvent { get; set; }

    /// <summary>Task templates only: days from the change to the due date; empty for no due date.</summary>
    [Display(Name = "Due after (days)")]
    public partial int? DueDays { get; set; }

    /// <summary>Task templates only: the task's priority.</summary>
    [Display(Name = "Priority")]
    public partial string? TaskPriority { get; set; }

    public bool HasTaskFields => LookupLists.HasTaskFields(List);

    public static readonly IReadOnlyList<(string Value, string Label)> TrainingKinds =
        [("training", "Training"), ("certification", "Certification")];

    public static readonly IReadOnlyList<(string Value, string Label)> TaskEvents =
        [("opened", "Opens (made when its first case worker is assigned)"), ("closed", "Closes"), ("reopened", "Reopens")];

    public static readonly IReadOnlyList<(string Value, string Label)> TaskPriorities =
        [("high", "High"), ("normal", "Normal"), ("low", "Low")];

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(NameProperty) { MessageText = "A name is needed." });
        BusinessRules.AddRule(new MinValue<int>(SortOrderProperty, 0) { MessageText = "Use 0 or more." });
        BusinessRules.AddRule(new ValidityRule(ValidityMonthsProperty));
        BusinessRules.AddRule(new DueDaysRule(DueDaysProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(LookupItemEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(LookupItemEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(LookupItemEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    [Create]
    private async Task Create(string list)
    {
        LoadProperty(ListProperty, LookupLists.Check(list));
        LoadProperty(SortOrderProperty, 100);
        LoadProperty(IsTeamProperty, list == LookupLists.AffiliationTypes);
        LoadProperty(TrainingKindProperty, list == LookupLists.TrainingTypes ? "training" : null);
        LoadProperty(ConsentServiceIdProperty, null);
        LoadProperty(TaskEventProperty, LookupLists.HasTaskFields(list) ? "opened" : null);
        LoadProperty(TaskPriorityProperty, LookupLists.HasTaskFields(list) ? "normal" : null);
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(string list, Guid id, [Inject] ILookupAdminDal dal)
    {
        var data = await dal.GetAsync(LookupLists.Check(list), id)
            ?? throw new RecordNotFoundException("That entry doesn't exist.");
        LoadProperty(ListProperty, list);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(DefinitionProperty, data.Definition);
        LoadProperty(SortOrderProperty, data.SortOrder);
        LoadProperty(RetiredProperty, data.Retired);
        LoadProperty(CodeProperty, data.Code);
        LoadProperty(VersionProperty, data.Version);
        LoadProperty(IsTeamProperty, data.IsTeam);
        LoadProperty(TrainingKindProperty, data.TrainingKind);
        LoadProperty(ValidityMonthsProperty, data.ValidityMonths);
        LoadProperty(RequiredProperty, data.Required);
        LoadProperty(ConsentServiceIdProperty, data.ConsentServiceId?.ToString());
        LoadProperty(TaskEventProperty, data.TaskEvent);
        LoadProperty(DueDaysProperty, data.DueDays);
        LoadProperty(TaskPriorityProperty, data.TaskPriority);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ILookupAdminDal dal)
    {
        var (id, version) = await dal.InsertAsync(ReadProperty(ListProperty), ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] ILookupAdminDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ReadProperty(ListProperty), ToData()));

    private LookupItemData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(NameProperty).Trim(),
        HasDefinition ? ListText.Clean(ReadProperty(DefinitionProperty)) : null,
        ReadProperty(SortOrderProperty), ReadProperty(RetiredProperty), null, ReadProperty(VersionProperty),
        HasTeamFlag && ReadProperty(IsTeamProperty),
        HasTrainingFields ? (ReadProperty(TrainingKindProperty) == "certification" ? "certification" : "training") : null,
        HasValidity ? ReadProperty(ValidityMonthsProperty) : null,
        HasRequiredFlag && ReadProperty(RequiredProperty),
        HasConsentService && Guid.TryParse(ReadProperty(ConsentServiceIdProperty), out var service) ? service : null,
        HasTaskFields ? Pick(TaskEvents, ReadProperty(TaskEventProperty), "opened") : null,
        HasTaskFields ? ReadProperty(DueDaysProperty) : null,
        HasTaskFields ? Pick(TaskPriorities, ReadProperty(TaskPriorityProperty), "normal") : null);

    /// <summary>The value when it is one of the choices, else the default.</summary>
    private static string Pick(IReadOnlyList<(string Value, string Label)> choices, string? value, string fallback)
        => choices.Any(c => c.Value == value) ? value! : fallback;

    /// <summary>A task's due date, when given, is 0 to 365 days after the change.</summary>
    private sealed class DueDaysRule : BusinessRule
    {
        public DueDaysRule(Csla.Core.IPropertyInfo primary)
            : base(primary)
        {
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is int days && days is < 0 or > 365)
                context.AddErrorResult("Use 0 to 365 days, or leave it empty for no due date.");
        }
    }

    /// <summary>A validity period, when given, is 1 to 240 months.</summary>
    private sealed class ValidityRule : BusinessRule
    {
        public ValidityRule(Csla.Core.IPropertyInfo primary)
            : base(primary)
        {
            InputProperties.Add(primary);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[PrimaryProperty!] is int months && months is < 1 or > 240)
                context.AddErrorResult("Use 1 to 240 months, or leave it empty.");
        }
    }
}

/// <summary>Display names for the lookup lists.</summary>
public static class ListText
{
    public static string ListName(string list) => list switch
    {
        LookupLists.InquiryTypes => "Inquiry types",
        LookupLists.ActivityTypes => "Activity types",
        LookupLists.CaseCategories => "Case categories",
        LookupLists.ConsentServices => "Services that need signed consent",
        LookupLists.PublicityTypes => "Publicity types",
        LookupLists.ProfessionalTypes => "Professional types",
        LookupLists.Languages => "Languages",
        LookupLists.AffiliationTypes => "Positions (affiliation types)",
        LookupLists.Skills => "Skills",
        LookupLists.TrainingTypes => "Trainings and certifications",
        LookupLists.ScreeningTypes => "Screening types",
        LookupLists.IncidentTypes => "Incident and reprimand types",
        LookupLists.MilestoneTypes => "Milestone types",
        LookupLists.TimeTypes => "Kinds of volunteer time",
        LookupLists.CaseTaskTemplates => "Standard case tasks",
        _ => list,
    };

    /// <summary>What a redundancy warning means, in words (ADM-4).</summary>
    public static string WarningText(string kind) => kind switch
    {
        "same_name" => "Same name",
        "similar_name" => "Similar name",
        "retired" => "Retired, with the same name: bring it back instead?",
        "parent" => "Same name as its parent",
        "child" => "Same name as one of its sub-tags",
        "name_is_keyword" => "This name is a keyword of",
        "keyword_is_name" => "A keyword is the name of",
        _ => kind,
    };

    /// <summary>Why two entries are listed as possible duplicates (ADM-4).</summary>
    public static string DuplicateText(string kind) => kind switch
    {
        "same_name" => "Same name",
        "similar_name" => "Similar name",
        "retired" => "Same name; one is retired",
        "parent" or "child" => "Same name as its parent or sub-tag",
        "name_is_keyword" or "keyword_is_name" => "A name is the other's keyword",
        _ => kind,
    };

    /// <summary>A task template's timing, such as "When a case opens, due in 2 days, high priority" (CASE-10).</summary>
    public static string TaskWhen(string taskEvent, int? dueDays, string? priority)
    {
        var when = taskEvent switch
        {
            "closed" => "When a case closes",
            "reopened" => "When a case reopens",
            _ => "When a case opens",
        };
        var due = dueDays switch
        {
            null => "no due date",
            0 => "due the same day",
            1 => "due in 1 day",
            _ => $"due in {dueDays} days",
        };
        return priority is "high" or "low" ? $"{when}, {due}, {priority} priority" : $"{when}, {due}";
    }

    /// <summary>Trims text, and turns blank into null.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
