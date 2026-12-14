using System.ComponentModel.DataAnnotations;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Access;

// Users and access (ADM-5 to ADM-10). Everything here is the Administrator's, checked again in
// SQL; alerts are each user's own.

/// <summary>An access code as the Administrator sees it: never the code itself (ADM-6).</summary>
[CslaImplementProperties]
public partial class AccessCodeInfo : ReadOnlyBase<AccessCodeInfo>
{
    public partial Guid Id { get; private set; }
    public partial string MadeFor { get; private set; }
    public partial DateTime CreatedAt { get; private set; }
    public partial string? CreatedBy { get; private set; }
    public partial DateTime ExpiresAt { get; private set; }
    public partial DateTime? UsedAt { get; private set; }
    public partial DateTime? RevokedAt { get; private set; }

    public string Status => UsedAt is not null ? "Used"
        : RevokedAt is not null ? "Withdrawn"
        : ExpiresAt <= DateTime.UtcNow ? "Expired"
        : "Unused";

    public bool CanRevoke => Status == "Unused";

    [FetchChild]
    private void FetchChild(AccessCodeData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(MadeForProperty, data.MadeFor);
        LoadProperty(CreatedAtProperty, data.CreatedAt);
        LoadProperty(CreatedByProperty, data.CreatedBy);
        LoadProperty(ExpiresAtProperty, data.ExpiresAt);
        LoadProperty(UsedAtProperty, data.UsedAt);
        LoadProperty(RevokedAtProperty, data.RevokedAt);
    }
}

/// <summary>Unused codes, and codes made in the last 90 days.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AccessCodeList : ReadOnlyListBase<AccessCodeList, AccessCodeInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AccessCodeList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch([Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<AccessCodeInfo> childPortal)
    {
        var rows = await dal.ListCodesAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "access-code",
            RecordIds: [.. rows.Select(r => r.Id)], Detail: "access codes"));
    }
}

/// <summary>
/// Makes an access code for a named person (ADM-6). <see cref="Code"/> is the only time the code
/// is ever shown: only its hash is stored.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class CreateAccessCodeCommand : CommandBase<CreateAccessCodeCommand>
{
    public partial string Code { get; private set; }
    public partial DateTime ExpiresAt { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(CreateAccessCodeCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));

    [Execute]
    private async Task Execute(string madeFor, [Inject] IAccessDal dal)
    {
        var code = AccessCodes.Generate();
        var data = await dal.CreateCodeAsync(madeFor, AccessCodes.Hash(code));
        LoadProperty(CodeProperty, code);
        LoadProperty(ExpiresAtProperty, data.ExpiresAt);
    }
}

/// <summary>Withdraws an unused access code.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class RevokeAccessCodeCommand : CommandBase<RevokeAccessCodeCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(RevokeAccessCodeCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));

    [Execute]
    private async Task Execute(Guid codeId, [Inject] IAccessDal dal)
    {
        await dal.RevokeCodeAsync(codeId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>A request for access (ADM-7): what the person entered and what the provider reported.</summary>
[CslaImplementProperties]
public partial class AccessRequestInfo : ReadOnlyBase<AccessRequestInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Provider { get; private set; }
    public partial string? TenantId { get; private set; }
    public partial string? ReportedEmail { get; private set; }
    public partial string? ReportedName { get; private set; }
    public partial string NameEntered { get; private set; }
    public partial string CodeMadeFor { get; private set; }
    public partial DateTime RequestedAt { get; private set; }
    public partial string Status { get; private set; }
    public partial string? DecidedBy { get; private set; }
    public partial DateTime? DecidedAt { get; private set; }
    public partial Guid? UserId { get; private set; }
    public partial string? UserName { get; private set; }

    public bool IsPending => Status == "pending";

    public string ProviderName => SignInProviders.DisplayName(Provider);

    [FetchChild]
    private void FetchChild(AccessRequestData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(ProviderProperty, data.Provider);
        LoadProperty(TenantIdProperty, data.TenantId);
        LoadProperty(ReportedEmailProperty, data.ReportedEmail);
        LoadProperty(ReportedNameProperty, data.ReportedName);
        LoadProperty(NameEnteredProperty, data.NameEntered);
        LoadProperty(CodeMadeForProperty, data.CodeMadeFor);
        LoadProperty(RequestedAtProperty, data.RequestedAt);
        LoadProperty(StatusProperty, data.Status);
        LoadProperty(DecidedByProperty, data.DecidedBy);
        LoadProperty(DecidedAtProperty, data.DecidedAt);
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(UserNameProperty, data.UserName);
    }
}

/// <summary>Pending requests first, then those decided in the last 90 days.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AccessRequestList : ReadOnlyListBase<AccessRequestList, AccessRequestInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AccessRequestList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    public AccessRequestInfo? Find(Guid id) => this.FirstOrDefault(r => r.Id == id);

    [Fetch]
    private async Task Fetch([Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<AccessRequestInfo> childPortal)
    {
        var rows = await dal.ListRequestsAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "access-request",
            RecordIds: [.. rows.Select(r => r.Id)], Detail: "access requests"));
    }
}

/// <summary>Declines a pending request; the person is told only that it wasn't approved (ADM-7).</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class DeclineAccessRequestCommand : CommandBase<DeclineAccessRequestCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(DeclineAccessRequestCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));

    [Execute]
    private async Task Execute(Guid requestId, [Inject] IAccessDal dal)
    {
        await dal.DeclineRequestAsync(requestId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>
/// The roles and permissions on a user as one check box each (requirements section 1). Shared by
/// <see cref="AccessApprovalEdit"/> and <see cref="UserEdit"/>.
/// </summary>
public static class RoleChoices
{
    public static readonly IReadOnlyList<(string Value, string Display, string Hint)> All =
    [
        (McmRoles.Director, "Director", "Sees every case and team record; approves closures."),
        (McmRoles.CaseWorker, "Case worker", "Works the cases they are assigned to."),
        (McmRoles.Intake, "Intake team", "Takes calls, tips and intakes."),
        (McmRoles.Administrator, "Administrator", "Users, access, lists and settings; no client records."),
        (McmRoles.Reporter, "Reporter", "Statistics only."),
        (McmPermissions.Download, "Download permission", "May download files."),
        (McmPermissions.Export, "Export permission", "May export lists and reports."),
    ];
}

/// <summary>
/// Approving a request (ADM-7): either a new user with their name, the email their content-free
/// notices go to (TASK-3), their person record (PER-12), roles and permissions; or adding the
/// account to an existing user (ADM-9). Saving creates the user and alerts the Directors (ADM-10).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class AccessApprovalEdit : BusinessBase<AccessApprovalEdit>
{
    public partial Guid RequestId { get; private set; }

    /// <summary>Add the account to this existing user instead of making a new one (ADM-9).</summary>
    [Display(Name = "Add to an existing user")]
    public partial Guid? ExistingUserId { get; set; }

    [Display(Name = "Name")]
    [StringLength(200)]
    public partial string? DisplayName { get; set; }

    [Display(Name = "Email for notices")]
    [StringLength(320)]
    public partial string? NoticeEmail { get; set; }

    [Display(Name = "Their person record")]
    public partial Guid? PersonId { get; set; }

    public partial bool Director { get; set; }
    public partial bool CaseWorker { get; set; }
    public partial bool Intake { get; set; }
    public partial bool Administrator { get; set; }
    public partial bool Reporter { get; set; }
    public partial bool Download { get; set; }
    public partial bool Export { get; set; }

    /// <summary>The user made or added to, once saved.</summary>
    public partial Guid? UserId { get; private set; }

    public bool AddsToExistingUser => ExistingUserId is not null;

    public bool HasRole(string role) => role switch
    {
        McmRoles.Director => Director,
        McmRoles.CaseWorker => CaseWorker,
        McmRoles.Intake => Intake,
        McmRoles.Administrator => Administrator,
        McmRoles.Reporter => Reporter,
        McmPermissions.Download => Download,
        McmPermissions.Export => Export,
        _ => false,
    };

    public void SetRole(string role, bool value)
    {
        switch (role)
        {
            case McmRoles.Director: Director = value; break;
            case McmRoles.CaseWorker: CaseWorker = value; break;
            case McmRoles.Intake: Intake = value; break;
            case McmRoles.Administrator: Administrator = value; break;
            case McmRoles.Reporter: Reporter = value; break;
            case McmPermissions.Download: Download = value; break;
            case McmPermissions.Export: Export = value; break;
        }
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new NewUserNameRule(DisplayNameProperty, ExistingUserIdProperty));
        BusinessRules.AddRule(new Dependency(ExistingUserIdProperty, DisplayNameProperty, NoticeEmailProperty));
        // Adding the account to an existing user leaves their notice email alone.
        BusinessRules.AddRule(new EmailRule(NoticeEmailProperty, skipWhenSet: ExistingUserIdProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(AccessApprovalEdit), new IsInRole(AuthorizationActions.CreateObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(AccessApprovalEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    /// <summary>Starts from what the person entered and what the provider reported.</summary>
    [Create]
    private async Task Create(Guid requestId, [Inject] IAccessDal dal)
    {
        var request = (await dal.ListRequestsAsync()).FirstOrDefault(r => r.Id == requestId && r.Status == "pending")
            ?? throw new ChangeRefusedException("That request was already decided, or doesn't exist.");
        LoadProperty(RequestIdProperty, request.Id);
        LoadProperty(DisplayNameProperty, request.NameEntered);
        LoadProperty(NoticeEmailProperty, request.ReportedEmail);
        await BusinessRules.CheckRulesAsync();
    }

    [Insert]
    private async Task Insert([Inject] IAccessDal dal)
    {
        var roles = RoleChoices.All.Select(r => r.Value).Where(HasRole).ToList();
        var existing = ReadProperty(ExistingUserIdProperty);
        var userId = await dal.ApproveRequestAsync(new AccessApproval(
            ReadProperty(RequestIdProperty), existing,
            ReadProperty(DisplayNameProperty), existing is null ? ReadProperty(NoticeEmailProperty) : null, ReadProperty(PersonIdProperty), roles));
        LoadProperty(UserIdProperty, userId);
    }

    /// <summary>A new user needs a name; adding to an existing user doesn't.</summary>
    private sealed class NewUserNameRule : BusinessRule
    {
        private readonly Csla.Core.IPropertyInfo _existing;

        public NewUserNameRule(Csla.Core.IPropertyInfo name, Csla.Core.IPropertyInfo existing) : base(name)
        {
            _existing = existing;
            InputProperties.Add(name);
            InputProperties.Add(existing);
        }

        protected override void Execute(IRuleContext context)
        {
            if (context.InputPropertyValues[_existing] is null
                && string.IsNullOrWhiteSpace(context.InputPropertyValues[PrimaryProperty!] as string))
                context.AddErrorResult("Enter the user's name.");
        }
    }
}

/// <summary>A plausible email address, or nothing. Not checked while <c>skipWhenSet</c> has a value.</summary>
public sealed class EmailRule : BusinessRule
{
    private readonly Csla.Core.IPropertyInfo? _skipWhenSet;

    public EmailRule(Csla.Core.IPropertyInfo property, Csla.Core.IPropertyInfo? skipWhenSet = null) : base(property)
    {
        _skipWhenSet = skipWhenSet;
        InputProperties.Add(property);
        if (skipWhenSet is not null)
            InputProperties.Add(skipWhenSet);
    }

    protected override void Execute(IRuleContext context)
    {
        if (_skipWhenSet is not null && context.InputPropertyValues[_skipWhenSet] is not null)
            return;
        if (context.InputPropertyValues[PrimaryProperty!] is string value && !string.IsNullOrWhiteSpace(value)
            && !new EmailAddressAttribute().IsValid(value.Trim()))
            context.AddErrorResult("That doesn't look like an email address.");
    }
}

/// <summary>A user in the Administrator's list.</summary>
[CslaImplementProperties]
public partial class UserInfo : ReadOnlyBase<UserInfo>
{
    public partial Guid Id { get; private set; }
    public partial string DisplayName { get; private set; }
    public partial bool IsActive { get; private set; }
    public partial DateTime? LastSignIn { get; private set; }
    public partial string RoleNames { get; private set; }
    public partial int Accounts { get; private set; }

    [FetchChild]
    private void FetchChild(UserSummaryData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(DisplayNameProperty, data.DisplayName);
        LoadProperty(IsActiveProperty, data.IsActive);
        LoadProperty(LastSignInProperty, data.LastSignIn);
        LoadProperty(RoleNamesProperty, string.Join(", ", RoleChoices.All.Where(r => data.Roles.Contains(r.Value)).Select(r => r.Display)));
        LoadProperty(AccountsProperty, data.Accounts);
    }
}

[DataPortalExtensions(Prefix = "Portal")]
public partial class UserList : ReadOnlyListBase<UserList, UserInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(UserList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    [Fetch]
    private async Task Fetch([Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<UserInfo> childPortal)
    {
        var rows = await dal.ListUsersAsync();
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "user", Detail: "user list"));
    }
}

/// <summary>A sign-in account of a user (ADM-9).</summary>
[CslaImplementProperties]
public partial class UserLoginInfo : ReadOnlyBase<UserLoginInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Provider { get; private set; }
    public partial string? Email { get; private set; }
    public partial string? Name { get; private set; }
    public partial DateTime AddedAt { get; private set; }
    public partial DateTime? LastUsed { get; private set; }

    public string ProviderName => SignInProviders.DisplayName(Provider);

    [FetchChild]
    private void FetchChild(UserLoginData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(ProviderProperty, data.Provider);
        LoadProperty(EmailProperty, data.Email);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(AddedAtProperty, data.AddedAt);
        LoadProperty(LastUsedProperty, data.LastUsed);
    }
}

public partial class UserLoginList : ReadOnlyListBase<UserLoginList, UserLoginInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<UserLoginData> rows, [Inject] IChildDataPortal<UserLoginInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>A passkey or authenticator app of a user (SEC-1): its kind and name, never a key or secret.</summary>
[CslaImplementProperties]
public partial class UserCredentialInfo : ReadOnlyBase<UserCredentialInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Kind { get; private set; }
    public partial string Name { get; private set; }
    public partial DateTime AddedAt { get; private set; }
    public partial DateTime? LastUsed { get; private set; }

    public string KindName => CredentialKinds.DisplayName(Kind);

    [FetchChild]
    private void FetchChild(CredentialData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(AddedAtProperty, data.CreatedAt);
        LoadProperty(LastUsedProperty, data.LastUsed);
    }
}

public partial class UserCredentialList : ReadOnlyListBase<UserCredentialList, UserCredentialInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<CredentialData> rows, [Inject] IChildDataPortal<UserCredentialInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>
/// Removes all of a user's passkeys and authenticator apps and lets them set up a new one the
/// next time they sign in (SEC-1). Alerts the Directors (ADM-10).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class ResetSecondFactorCommand : CommandBase<ResetSecondFactorCommand>
{
    public partial bool Done { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(ResetSecondFactorCommand), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));

    [Execute]
    private async Task Execute(Guid userId, [Inject] ISecondFactorDal dal)
    {
        await dal.ResetAsync(userId);
        LoadProperty(DoneProperty, true);
    }
}

/// <summary>
/// A user (ADM-7 to ADM-9): name, notice email, person record, active or disabled, roles and
/// permissions, and sign-in accounts (which can be removed). Disabling ends their sessions at
/// once (ADM-8); role, permission, status and account changes alert the Directors (ADM-10).
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class UserEdit : BusinessBase<UserEdit>
{
    public partial Guid Id { get; private set; }

    [Display(Name = "Name")]
    [StringLength(200)]
    public partial string DisplayName { get; set; }

    [Display(Name = "Email for notices")]
    [StringLength(320)]
    public partial string? NoticeEmail { get; set; }

    [Display(Name = "Their person record")]
    public partial Guid? PersonId { get; set; }

    public partial string? PersonName { get; private set; }

    [Display(Name = "Can sign in")]
    public partial bool IsActive { get; set; }

    public partial DateTime? LastSignIn { get; private set; }

    public partial bool Director { get; set; }
    public partial bool CaseWorker { get; set; }
    public partial bool Intake { get; set; }
    public partial bool Administrator { get; set; }
    public partial bool Reporter { get; set; }
    public partial bool Download { get; set; }
    public partial bool Export { get; set; }

    public partial UserLoginList Logins { get; private set; }

    /// <summary>The user's passkeys and authenticator apps (SEC-1), reset with <see cref="ResetSecondFactorCommand"/>.</summary>
    public partial UserCredentialList Credentials { get; private set; }

    /// <summary>True when the user sets up a new second step at their next sign-in (new, or after a reset).</summary>
    public partial bool SecondFactorSetupOpen { get; private set; }

    /// <summary>Accounts to remove when saved, comma-separated (a plain string serializes everywhere).</summary>
    public partial string RemovedLoginIds { get; private set; }

    private List<Guid> RemovedIds => [.. ReadProperty(RemovedLoginIdsProperty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)];

    public bool HasRole(string role) => role switch
    {
        McmRoles.Director => Director,
        McmRoles.CaseWorker => CaseWorker,
        McmRoles.Intake => Intake,
        McmRoles.Administrator => Administrator,
        McmRoles.Reporter => Reporter,
        McmPermissions.Download => Download,
        McmPermissions.Export => Export,
        _ => false,
    };

    public void SetRole(string role, bool value)
    {
        switch (role)
        {
            case McmRoles.Director: Director = value; break;
            case McmRoles.CaseWorker: CaseWorker = value; break;
            case McmRoles.Intake: Intake = value; break;
            case McmRoles.Administrator: Administrator = value; break;
            case McmRoles.Reporter: Reporter = value; break;
            case McmPermissions.Download: Download = value; break;
            case McmPermissions.Export: Export = value; break;
        }
    }

    public bool IsRemoved(Guid loginId) => RemovedIds.Contains(loginId);

    /// <summary>Marks an account to be removed (or keeps it again) when the user is saved.</summary>
    public void ToggleRemoveLogin(Guid loginId)
    {
        var ids = RemovedIds;
        if (!ids.Remove(loginId))
            ids.Add(loginId);
        SetProperty(RemovedLoginIdsProperty, string.Join(',', ids));
    }

    protected override void AddBusinessRules()
    {
        base.AddBusinessRules();
        BusinessRules.AddRule(new Required(DisplayNameProperty) { MessageText = "Enter the user's name." });
        BusinessRules.AddRule(new EmailRule(NoticeEmailProperty));
    }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
    {
        BusinessRules.AddRule(typeof(UserEdit), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));
        BusinessRules.AddRule(typeof(UserEdit), new IsInRole(AuthorizationActions.EditObject, McmRoles.Administrator));
    }

    [Fetch]
    private async Task Fetch(Guid id, [Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<UserLoginList> loginsPortal,
        [Inject] IChildDataPortal<UserCredentialList> credentialsPortal)
    {
        var data = await dal.GetUserAsync(id);
        LoadProperty(IdProperty, data.Id);
        LoadProperty(DisplayNameProperty, data.DisplayName);
        LoadProperty(NoticeEmailProperty, data.NoticeEmail);
        LoadProperty(PersonIdProperty, data.PersonId);
        LoadProperty(PersonNameProperty, data.PersonName);
        LoadProperty(IsActiveProperty, data.IsActive);
        LoadProperty(LastSignInProperty, data.LastSignIn);
        LoadProperty(DirectorProperty, data.Roles.Contains(McmRoles.Director));
        LoadProperty(CaseWorkerProperty, data.Roles.Contains(McmRoles.CaseWorker));
        LoadProperty(IntakeProperty, data.Roles.Contains(McmRoles.Intake));
        LoadProperty(AdministratorProperty, data.Roles.Contains(McmRoles.Administrator));
        LoadProperty(ReporterProperty, data.Roles.Contains(McmRoles.Reporter));
        LoadProperty(DownloadProperty, data.Roles.Contains(McmPermissions.Download));
        LoadProperty(ExportProperty, data.Roles.Contains(McmPermissions.Export));
        LoadProperty(LoginsProperty, await loginsPortal.FetchChildAsync(data.Logins));
        LoadProperty(CredentialsProperty, await credentialsPortal.FetchChildAsync(data.Credentials));
        LoadProperty(SecondFactorSetupOpenProperty, data.SecondFactorSetupOpen);
        LoadProperty(RemovedLoginIdsProperty, string.Empty);
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "user", RecordIds: [id]));
        await BusinessRules.CheckRulesAsync();
    }

    [Update]
    private async Task Update([Inject] IAccessDal dal, [Inject] IChildDataPortal<UserLoginList> loginsPortal,
        [Inject] IChildDataPortal<UserCredentialList> credentialsPortal)
    {
        var id = ReadProperty(IdProperty);
        await dal.UpdateUserAsync(new UserUpdateData(
            id, ReadProperty(DisplayNameProperty), ReadProperty(NoticeEmailProperty), ReadProperty(PersonIdProperty),
            ReadProperty(IsActiveProperty), [.. RoleChoices.All.Select(r => r.Value).Where(HasRole)],
            RemovedIds));
        // Show what's left after the removals.
        var fresh = await dal.GetUserAsync(id);
        LoadProperty(LoginsProperty, await loginsPortal.FetchChildAsync(fresh.Logins));
        LoadProperty(CredentialsProperty, await credentialsPortal.FetchChildAsync(fresh.Credentials));
        LoadProperty(SecondFactorSetupOpenProperty, fresh.SecondFactorSetupOpen);
        LoadProperty(PersonNameProperty, fresh.PersonName);
        LoadProperty(RemovedLoginIdsProperty, string.Empty);
    }
}

/// <summary>Team members not yet linked to a user, to link a user to (PER-12).</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class UnlinkedPeopleList : ReadOnlyListBase<UnlinkedPeopleList, LookupInfo>
{
    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(UnlinkedPeopleList), new IsInRole(AuthorizationActions.GetObject, McmRoles.Administrator));

    /// <param name="keepPersonId">The person already linked to the user being edited (Guid.Empty for none).</param>
    [Fetch]
    private async Task Fetch(Guid keepPersonId, [Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<LookupInfo> childPortal)
    {
        var rows = await dal.ListUnlinkedPeopleAsync(keepPersonId == Guid.Empty ? null : keepPersonId);
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
        await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "person",
            RecordIds: [.. rows.Select(r => r.Id)], Detail: "team members without a user"));
    }
}

/// <summary>One of the signed-in user's own alerts.</summary>
[CslaImplementProperties]
public partial class AlertInfo : ReadOnlyBase<AlertInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Kind { get; private set; }
    public partial string? RecordType { get; private set; }
    public partial Guid? RecordId { get; private set; }
    public partial string? RecordLabel { get; private set; }
    public partial DateTime RaisedAt { get; private set; }
    public partial DateTime? ReadAt { get; private set; }

    /// <summary>The person the alert is about, for a link to them (PEP alerts).</summary>
    public partial Guid? PersonId { get; private set; }

    public bool IsUnread => ReadAt is null;

    public string Text => Kind switch
    {
        AlertKinds.AccessChange => $"Access changed: {RecordLabel ?? "a user"} (new user, account, roles, permissions or status).",
        AlertKinds.AccessLockout => "An account was locked out after 5 wrong access codes in an hour.",
        AlertKinds.SecondFactorReset => $"Second step reset: {RecordLabel ?? "a user"} sets up a new passkey or authenticator app at their next sign-in.",
        AlertKinds.ClosureRequest => RecordLabel is null
            ? "A case worker asked to close a case you can't open now."
            : $"Closure requested for case {RecordLabel}: approve or decline it on the case.",
        AlertKinds.SecondFactorLockout => $"Second-factor codes locked: {RecordLabel ?? "a user"} (5 wrong authenticator-app codes in an hour).",
        AlertKinds.NewTip => RecordLabel is null
            ? "A new tip was attached to a case of yours, but you can't open it now."
            : $"New tip {RecordLabel} attached to a case of yours: review it.",
        AlertKinds.PossibleMatch => "Possible connection between two people: review it under Possible connections.",
        AlertKinds.RelatedCase => RecordLabel is null
            ? "A Director linked a case of yours to a related case, but you can't open it now."
            : $"Case {RecordLabel} was linked to a related case: see its related cases.",
        AlertKinds.PepRequest => RecordLabel is null
            ? "Someone asked the Directors to designate a person as a PEP, but you can't open the person now."
            : $"Someone asked the Directors to designate {RecordLabel} as a PEP.",
        AlertKinds.PepLinked => RecordLabel is null
            ? "A PEP was linked to a case or an inquiry, but you can't open the file now."
            : $"A PEP turned up again: {RecordLabel}.",
        _ => "Alert.",
    };

    [FetchChild]
    private void FetchChild(AlertData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(KindProperty, data.Kind);
        LoadProperty(RecordTypeProperty, data.RecordType);
        LoadProperty(RecordIdProperty, data.RecordId);
        LoadProperty(RecordLabelProperty, data.RecordLabel);
        LoadProperty(RaisedAtProperty, data.RaisedAt);
        LoadProperty(ReadAtProperty, data.ReadAt);
        LoadProperty(PersonIdProperty, data.PersonId);
    }
}

/// <summary>The signed-in user's alerts: unread ones, and those from the last 30 days.</summary>
[DataPortalExtensions(Prefix = "Portal")]
public partial class AlertList : ReadOnlyListBase<AlertList, AlertInfo>
{
    [Fetch]
    private async Task Fetch([Inject] IAccessDal dal, [Inject] IAuditDal audit, [Inject] IChildDataPortal<AlertInfo> childPortal)
    {
        var rows = await dal.ListAlertsAsync();
        // A case number shown on an alert is a view of that case.
        Guid[] cases = [.. rows.Where(r => r.RecordType == "case" && r.RecordId is not null && r.RecordLabel is not null)
            .Select(r => r.RecordId!.Value).Distinct()];
        if (cases.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.View, RecordType: "case", RecordIds: cases, Detail: "alerts"));
        // PEP-5: the numbers of cases the user can't open, named on PEP alerts, are case lookups.
        Guid[] lookedUp = [.. rows.Where(r => r.RecordLabel is not null).SelectMany(r => r.LookedUpCaseIds ?? []).Distinct()];
        if (lookedUp.Length > 0)
            await audit.WriteAccessAsync(new AccessLogEntry(AccessAction.CaseLookup, RecordType: "case", RecordIds: lookedUp, Detail: "pep alerts"));
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>Marks one of the user's own alerts as read.</summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class MarkAlertReadCommand : CommandBase<MarkAlertReadCommand>
{
    public partial bool Done { get; private set; }

    [Execute]
    private async Task Execute(Guid alertId, [Inject] IAccessDal dal)
    {
        await dal.MarkAlertReadAsync(alertId);
        LoadProperty(DoneProperty, true);
    }
}
