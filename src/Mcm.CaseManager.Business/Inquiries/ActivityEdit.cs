using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>
/// Something that happened on an inquiry (ACT-1): a call, meeting, research, ... Activities
/// are never deleted; corrections are edits, and the change log keeps the earlier text (ACT-3).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ActivityEdit : BusinessBase<ActivityEdit>
{
    public partial Guid Id { get; private set; }

    public partial Guid? InquiryId { get; private set; }

    public partial Guid? CaseId { get; private set; }

    /// <summary>The inquiry's or case's number, for display.</summary>
    public partial string? ParentNumber { get; private set; }

    [Display(Name = "Kind of activity")]
    public partial Guid TypeId { get; set; }

    /// <summary>The saved type's name, shown even after the type is retired.</summary>
    public partial string? TypeName { get; private set; }

    [Display(Name = "When")]
    public partial DateTimeOffset OccurredAt { get; set; }

    [Display(Name = "Minutes")]
    public partial int? DurationMinutes { get; set; }

    [Display(Name = "Who took part")]
    [StringLength(1000)]
    public partial string? Participants { get; set; }

    [Display(Name = "What happened")]
    [StringLength(20000)]
    public partial string? Narrative { get; set; }

    [Display(Name = "Next steps")]
    [StringLength(4000)]
    public partial string? NextSteps { get; set; }

    [Display(Name = "Source of this information")]
    public partial string? InformationSource { get; set; }

    public partial string? RecordedByName { get; private set; }

    public partial long Version { get; private set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new ChosenRule(TypeIdProperty, "Choose the kind of activity."));
        BusinessRules.AddRule(new NotInFutureRule(OccurredAtProperty, "An activity can't be in the future. Use next steps for what's planned."));
        BusinessRules.AddRule(new OptionalRangeRule(DurationMinutesProperty, 0, 10080, "Enter the minutes it took (up to a week), or leave it empty."));
        BusinessRules.AddRule(new OneOfRule(InformationSourceProperty, InquiryValues.Sources, allowEmpty: true, "Choose where this came from."));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.RecordRoles));
        BusinessRules.AddRule(typeof(ActivityEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.RecordRoles));
    }

    /// <summary>A new activity on an inquiry.</summary>
    [Create]
    private async Task CreateForInquiry(Guid inquiryId, [Inject] IInquiryDal inquiries)
    {
        var inquiry = await inquiries.GetAsync(inquiryId)
            ?? throw new RecordNotFoundException("This inquiry doesn't exist, or you can't see it.");
        LoadProperty(InquiryIdProperty, inquiry.Id);
        LoadProperty(ParentNumberProperty, inquiry.Number);
        var now = DateTimeOffset.UtcNow;
        LoadProperty(OccurredAtProperty, new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero));
        await BusinessRules.CheckRulesAsync();
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IActivityDal dal, [Inject] IAuditDal audit, [Inject] IDalSessionFactory sessions)
    {
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(id);
        if (data is null)
        {
            await audit.WriteAccessAsync(new AccessLogEntry(
                AccessAction.AccessDenied, RecordType: "activity", RecordIds: [id], Detail: "not found or not visible"));
            await session.CommitAsync();
            throw new RecordNotFoundException("This activity doesn't exist, or you can't see it.");
        }
        LoadProperty(IdProperty, data.Id);
        LoadProperty(InquiryIdProperty, data.InquiryId);
        LoadProperty(CaseIdProperty, data.CaseId);
        LoadProperty(ParentNumberProperty, data.ParentNumber);
        LoadProperty(TypeIdProperty, data.TypeId);
        LoadProperty(TypeNameProperty, data.TypeName);
        LoadProperty(OccurredAtProperty, data.OccurredAt);
        LoadProperty(DurationMinutesProperty, data.DurationMinutes);
        LoadProperty(ParticipantsProperty, data.Participants);
        LoadProperty(NarrativeProperty, data.Narrative);
        LoadProperty(NextStepsProperty, data.NextSteps);
        LoadProperty(InformationSourceProperty, data.InformationSource);
        LoadProperty(RecordedByNameProperty, data.RecordedByName);
        LoadProperty(VersionProperty, data.Version);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "activity", RecordIds: [id], CaseId: data.CaseId));
        await session.CommitAsync();
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IActivityDal dal)
    {
        var (id, version) = await dal.InsertAsync(ToData());
        LoadProperty(IdProperty, id);
        LoadProperty(VersionProperty, version);
    }

    [Update]
    private async Task Update([Inject] IActivityDal dal)
        => LoadProperty(VersionProperty, await dal.UpdateAsync(ToData()));

    private ActivityData ToData() => new(
        ReadProperty(IdProperty), ReadProperty(InquiryIdProperty), ReadProperty(CaseIdProperty), null,
        ReadProperty(TypeIdProperty), ReadProperty(OccurredAtProperty), ReadProperty(DurationMinutesProperty),
        HelpRequestEdit.Clean(ReadProperty(ParticipantsProperty)), HelpRequestEdit.Clean(ReadProperty(NarrativeProperty)),
        HelpRequestEdit.Clean(ReadProperty(NextStepsProperty)), HelpRequestEdit.Blank(ReadProperty(InformationSourceProperty)),
        null, ReadProperty(VersionProperty));
}
