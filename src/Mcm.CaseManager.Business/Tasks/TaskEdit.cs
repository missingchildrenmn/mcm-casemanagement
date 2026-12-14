using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Tasks;

/// <summary>
/// A task (TASK-1): title, owner, due date, priority, status, an optional linked record, and
/// completion (who, when, note). A task linked to a record is visible to everyone who may see
/// the record; an unlinked one to its owner, its creator and Directors.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class TaskEdit : BusinessBase<TaskEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Task")]
    [StringLength(300)]
    public partial string Title { get; set; }

    [Display(Name = "Notes")]
    [StringLength(4000)]
    public partial string? Notes { get; set; }

    [Display(Name = "Who does it")]
    public partial Guid OwnerUserId { get; set; }

    public partial string? OwnerName { get; private set; }

    [Display(Name = "Due")]
    public partial DateTime? DueOn { get; set; }

    [Display(Name = "Priority")]
    public partial string Priority { get; set; }

    public partial string Status { get; private set; }

    /// <summary>person, inquiry or case; null when the task isn't linked to a record.</summary>
    public partial string? RecordKind { get; private set; }

    public partial Guid? RecordId { get; private set; }

    public partial string? RecordLabel { get; private set; }

    /// <summary>For a take-down task (CASE-30): the publicity to take down; completing the task records its end date.</summary>
    public partial Guid? PublicityId { get; private set; }

    public partial string? PublicityLabel { get; private set; }

    /// <summary>For a follow-up task (REF-2): the referral, on the task's case or inquiry.</summary>
    public partial Guid? ReferralId { get; private set; }

    public partial string? ReferralLabel { get; private set; }

    public partial DateTimeOffset? CompletedAt { get; private set; }

    public partial string? CompletedByName { get; private set; }

    [Display(Name = "How it ended")]
    [StringLength(4000)]
    public partial string? CompletionNote { get; set; }

    public partial string? CreatedByName { get; private set; }

    public partial long Version { get; private set; }

    public bool IsOpen => Status == TaskValues.StatusOpen;

    /// <summary>Marks the task done (TASK-1); the time and who did it are recorded when saved.</summary>
    public void Complete(string? note) => ChangeStatus(TaskValues.StatusDone, note);

    /// <summary>Marks the task as no longer needed.</summary>
    public void Cancel(string? note) => ChangeStatus(TaskValues.StatusCancelled, note);

    /// <summary>Opens a done or cancelled task again; its completion is cleared.</summary>
    public void Reopen() => ChangeStatus(TaskValues.StatusOpen, null);

    private void ChangeStatus(string status, string? note)
    {
        if (!CanWriteProperty(PriorityProperty))
            throw new Csla.Security.SecurityException("You can't change this task.");
        SetProperty(StatusProperty, status);
        CompletionNote = status == TaskValues.StatusOpen ? null : note;
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(TitleProperty) { MessageText = "Say what needs doing." });
        BusinessRules.AddRule(new ChosenRule(OwnerUserIdProperty, "Choose who does it."));
        BusinessRules.AddRule(new OneOfRule(PriorityProperty, TaskValues.Priorities, allowEmpty: false, "Choose a priority."));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(TaskEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(TaskEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(TaskEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    /// <summary>A new task not linked to any record, for the current user.</summary>
    [Create]
    private async Task Create([Inject] IUserContext user)
    {
        LoadDefaults(user);
        await BusinessRules.CheckRulesAsync();
    }

    /// <summary>
    /// A new task on a record the user may see (person, inquiry or case); or a follow-up task on
    /// a referral (REF-2), which is linked to the referral's case or inquiry.
    /// </summary>
    [Create]
    private async Task CreateForRecord(string recordKind, Guid recordId, [Inject] IUserContext user, [Inject] ITaskDal dal,
            [Inject] IReferralDal referrals, [Inject] IAuditDal audit)
    {
        Guid? referralId = null;
        string? referralLabel = null;
        if (TaskValues.CheckKind(recordKind) == RecordRef.Referral)
        {
            var referral = await referrals.GetAsync(recordId)
                ?? throw new RecordNotFoundException("That referral doesn't exist, or you can't see it.");
            referralId = referral.Id;
            referralLabel = $"Referral to {referral.OrganizationName}";
            // The screen names the referral.
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "referral", RecordIds: [referral.Id],
                CaseId: referral.CaseId, Detail: "new task"));
            recordKind = referral.CaseId is not null ? RecordRef.Case : RecordRef.Inquiry;
            recordId = referral.CaseId ?? referral.InquiryId!.Value;
        }
        var record = new RecordRef(recordKind, recordId);
        var label = await dal.GetRecordLabelAsync(record)
            ?? throw new RecordNotFoundException("That record doesn't exist, or you can't see it.");
        // The new-task screen shows the record's name or number.
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: record.Kind, RecordIds: [record.Id],
            CaseId: record.CaseId, Detail: "new task"));
        LoadDefaults(user);
        LoadProperty(RecordKindProperty, record.Kind);
        LoadProperty(RecordIdProperty, record.Id);
        LoadProperty(RecordLabelProperty, label);
        LoadProperty(PublicityIdProperty, null);
        LoadProperty(PublicityLabelProperty, null);
        LoadProperty(ReferralIdProperty, referralId);
        LoadProperty(ReferralLabelProperty, referralLabel);
        await BusinessRules.CheckRulesAsync();
    }

    private void LoadDefaults(IUserContext user)
    {
        LoadProperty(OwnerUserIdProperty, user.UserId ?? Guid.Empty);
        LoadProperty(PriorityProperty, TaskValues.PriorityNormal);
        LoadProperty(StatusProperty, TaskValues.StatusOpen);
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] ITaskDal dal, [Inject] IAuditDal audit)
    {
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "task", RecordIds: [id], Detail: "not found or not visible"));
            throw new RecordNotFoundException("This task doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(TitleProperty, data.Title);
        LoadProperty(NotesProperty, data.Notes);
        LoadProperty(OwnerUserIdProperty, data.OwnerUserId);
        LoadProperty(OwnerNameProperty, data.OwnerName);
        LoadProperty(DueOnProperty, data.DueOn?.ToDateTime(TimeOnly.MinValue));
        LoadProperty(PriorityProperty, data.Priority);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(RecordKindProperty, data.Record?.Kind);
        LoadProperty(RecordIdProperty, data.Record?.Id);
        LoadProperty(RecordLabelProperty, data.RecordLabel);
        LoadProperty(PublicityIdProperty, data.PublicityId);
        LoadProperty(PublicityLabelProperty, data.PublicityLabel);
        LoadProperty(ReferralIdProperty, data.ReferralId);
        LoadProperty(ReferralLabelProperty, data.ReferralLabel);
        LoadProperty(CompletedAtProperty, data.CompletedAt);
        LoadProperty(CompletedByNameProperty, data.CompletedByName);
        LoadProperty(CompletionNoteProperty, data.CompletionNote);
        LoadProperty(CreatedByNameProperty, data.CreatedByName);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "task", RecordIds: [id], CaseId: data.Record?.CaseId));
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] ITaskDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] ITaskDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));

    private TaskData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(TitleProperty).Trim(), HelpRequestEdit.Clean(ReadProperty(NotesProperty)),
        ReadProperty(OwnerUserIdProperty), null,
        ReadProperty(DueOnProperty) is { } due ? DateOnly.FromDateTime(due) : null,
        ReadProperty(PriorityProperty), ReadProperty(StatusProperty),
        ReadProperty(RecordKindProperty) is { } kind && ReadProperty(RecordIdProperty) is { } recordId ? new RecordRef(kind, recordId) : null,
        null, null, null, HelpRequestEdit.Clean(ReadProperty(CompletionNoteProperty)), null, ReadProperty(VersionProperty),
        ReferralId: ReadProperty(ReferralIdProperty));
}

/// <summary>The fixed value lists for tasks, as stored, with display names.</summary>
public static class TaskValues
{
    public const string StatusOpen = "open";
    public const string StatusDone = "done";
    public const string StatusCancelled = "cancelled";
    public const string PriorityNormal = "normal";

    public static readonly IReadOnlyList<(string Value, string Display)> Priorities =
    [
        ("high", "High"),
        ("normal", "Normal"),
        ("low", "Low"),
    ];

    public static readonly IReadOnlyList<(string Value, string Display)> Statuses =
    [
        (StatusOpen, "Open"),
        (StatusDone, "Done"),
        (StatusCancelled, "Cancelled"),
    ];

    /// <summary>Accepts only the record kinds a task can be on: a person, inquiry or case, or a referral for its follow-up tasks.</summary>
    public static string CheckKind(string kind) => kind switch
    {
        RecordRef.Person or RecordRef.Inquiry or RecordRef.Case or RecordRef.Referral => kind,
        _ => throw new ArgumentException("A person, inquiry, case or referral is needed.", nameof(kind)),
    };

    /// <summary>Accepts only the record kinds a task or file is linked to: a person, inquiry or case.</summary>
    public static string CheckLinkKind(string kind) => kind switch
    {
        RecordRef.Person or RecordRef.Inquiry or RecordRef.Case => kind,
        _ => throw new ArgumentException("A person, inquiry or case is needed.", nameof(kind)),
    };

    public static string Display(IReadOnlyList<(string Value, string Display)> list, string? value)
        => PersonValues.Display(list, value);
}
