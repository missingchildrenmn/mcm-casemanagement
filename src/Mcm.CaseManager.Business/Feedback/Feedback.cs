using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Feedback;

// Feedback about the app while it is being tested (development and test databases only). The
// page is recorded as its route pattern and component name, never its address, so no record
// ids or query strings are stored. A triage agent answers through the status, issue link and
// reply (deploy/runbooks/feedback-triage.md).

/// <summary>New feedback from the signed-in user about a page.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class FeedbackEdit : BusinessBase<FeedbackEdit>
{
    public partial Guid Id { get; private set; }

    /// <summary>Whether this database takes feedback; the form shows a notice instead when it doesn't.</summary>
    public partial bool IsOpen { get; private set; }

    public partial string? PageRoute { get; private set; }
    public partial string? PageComponent { get; private set; }

    [Display(Name = "Your feedback")]
    [StringLength(FeedbackLimits.Body)]
    public partial string Body { get; set; }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(BodyProperty) { MessageText = "Write your feedback first." });
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        var all = McmRoles.All.ToArray();
        BusinessRules.AddRule(typeof(FeedbackEdit), new IsInRole(AuthorizationActions.CreateObject, all));
        BusinessRules.AddRule(typeof(FeedbackEdit), new IsInRole(AuthorizationActions.EditObject, all));
    }

    /// <param name="pageRoute">The route pattern of the page the user came from, or empty.</param>
    /// <param name="pageComponent">That page's component name, or empty.</param>
    [Create]
    private async Task Create(string pageRoute, string pageComponent, [Inject] IFeedbackDal dal)
    {
        LoadProperty(IsOpenProperty, await dal.IsOpenAsync());
        LoadProperty(PageRouteProperty, string.IsNullOrWhiteSpace(pageRoute) ? null : pageRoute.Trim());
        LoadProperty(PageComponentProperty, string.IsNullOrWhiteSpace(pageComponent) ? null : pageComponent.Trim());
        LoadProperty(BodyProperty, string.Empty);
        // Rules aren't checked yet, so a fresh form doesn't open with an error: typing checks
        // them, the page keeps Send disabled while the text is empty, and the data layer refuses
        // empty feedback anyway.
    }

    [Insert]
    private async Task Insert([Inject] IFeedbackDal dal)
        => LoadProperty(IdProperty, await dal.AddAsync(new FeedbackNew(
            ReadProperty(BodyProperty), ReadProperty(PageRouteProperty), ReadProperty(PageComponentProperty), AppVersion)));

    /// <summary>The running build, so the triage agent knows which code the feedback is about.</summary>
    private static string? AppVersion
        => Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
}

/// <summary>One piece of feedback, with what triage did with it.</summary>
[CslaImplementProperties]
public partial class FeedbackInfo : ReadOnlyBase<FeedbackInfo>
{
    public partial Guid Id { get; private set; }
    public partial DateTime SubmittedAt { get; private set; }
    public partial string UserName { get; private set; }
    public partial string? PageRoute { get; private set; }
    public partial string Body { get; private set; }
    public partial string Status { get; private set; }
    public partial string? IssueUrl { get; private set; }
    public partial string? Reply { get; private set; }
    public partial DateTime? RepliedAt { get; private set; }

    /// <summary>The status in words.</summary>
    public string StatusText => Status switch
    {
        "new" => "Received",
        "triaged" => "Looked at",
        "issue_opened" => "Issue opened",
        "answered" => "Answered",
        "closed" => "Closed",
        _ => Status,
    };

    [FetchChild]
    private void FetchChild(FeedbackData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(SubmittedAtProperty, data.SubmittedAt);
        LoadProperty(UserNameProperty, data.UserName);
        LoadProperty(PageRouteProperty, data.PageRoute);
        LoadProperty(BodyProperty, data.Body);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(IssueUrlProperty, data.IssueUrl);
        LoadProperty(ReplyProperty, data.Reply);
        LoadProperty(RepliedAtProperty, data.RepliedAt);
    }
}

/// <summary>The user's own feedback, or everyone's for an Administrator; newest first.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class FeedbackList : ReadOnlyListBase<FeedbackList, FeedbackInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(FeedbackList), new IsInRole(AuthorizationActions.GetObject, McmRoles.All.ToArray()));

    /// <param name="everyone">Everyone's feedback (Administrators only) instead of the user's own.</param>
    [Fetch]
    private async Task Fetch(bool everyone, [Inject] IFeedbackDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] IChildDataPortal<FeedbackInfo> childPortal)
    {
        await using var session = await sessions.BeginAsync();
        var rows = everyone ? await dal.ListAllAsync() : await dal.ListOwnAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        // Free text can hold anything despite the warning, so every read is logged, own included.
        if (rows.Count > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "feedback", RecordIds: [.. rows.Select(r => r.Id)], Detail: everyone ? "all" : "own"));
        await session.CommitAsync();
    }
}
