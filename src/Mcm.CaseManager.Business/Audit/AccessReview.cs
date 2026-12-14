using System.Globalization;
using System.Text;
using Csla;
using Csla.Rules;
using Csla.Rules.CommonRules;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Business.Audit;

/// <summary>
/// The quarterly access review (AUD-5; Directors): who has which roles, sign-in accounts, second
/// step and case assignments, when they last signed in, what looks wrong, and every access
/// change in the period (ADM-10). Logged as a report, or an export, naming the cases it lists.
/// </summary>
[CslaImplementProperties]
[DataPortalExtensions(Prefix = "Portal")]
public partial class AccessReview : ReadOnlyBase<AccessReview>
{
    /// <summary>A user who hasn't signed in for this many days is flagged.</summary>
    public const int IdleDays = 90;

    public partial DateTime From { get; private set; }
    public partial DateTime To { get; private set; }
    public partial AccessReviewUserList Users { get; private set; }
    public partial AccessChangeList Changes { get; private set; }

    /// <summary>The period had more changes than the report lists; the oldest are left out.</summary>
    public partial bool ChangesTruncated { get; private set; }

    [ObjectAuthorizationRules]
    public static void AddObjectAuthorizationRules()
        => BusinessRules.AddRule(typeof(AccessReview), new IsInRole(AuthorizationActions.GetObject, McmRoles.Director));

    /// <param name="forExport">Logged as an export; needs the Export permission (ADM-3).</param>
    [Fetch]
    private async Task Fetch(DateTime from, DateTime to, bool forExport, [Inject] IAccessReviewDal dal, [Inject] IAuditDal audit,
        [Inject] IDalSessionFactory sessions, [Inject] ApplicationContext applicationContext,
        [Inject] IChildDataPortal<AccessReviewUserList> usersPortal, [Inject] IChildDataPortal<AccessChangeList> changesPortal)
    {
        if (forExport && !McmPermissions.Has(applicationContext.Principal, McmPermissions.Export))
            throw new Csla.Security.SecurityException("Exporting needs the Export permission.");
        var (start, end) = Reports.ReportPeriod.Check(from, to);
        await using var session = await sessions.BeginAsync();
        var data = await dal.GetAsync(McmTime.StartOfDay(start), McmTime.StartOfDay(end.AddDays(1)))
            ?? throw new Csla.Security.SecurityException("The access review is for Directors.");
        LoadProperty(FromProperty, from.Date);
        LoadProperty(ToProperty, to.Date);
        LoadProperty(UsersProperty, await usersPortal.FetchChildAsync(data.Users));
        LoadProperty(ChangesProperty, await changesPortal.FetchChildAsync(data.Changes));
        LoadProperty(ChangesTruncatedProperty, data.ChangesTruncated);
        var cases = data.Users.SelectMany(u => u.Assignments).Select(a => a.CaseId).Distinct().ToArray();
        await audit.WriteAccessAsync(new AccessLogEntry(forExport ? AccessAction.Export : AccessAction.Report, RecordType: "case",
            RecordIds: cases, Detail: $"access review {start:yyyy-MM-dd} to {end:yyyy-MM-dd}"));
        await session.CommitAsync();
    }

    /// <summary>
    /// The review as CSV (RFC 4180): a line per user, then, after an empty line, a line per access
    /// change in the period, so the saved file is the whole review.
    /// </summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("User,Status,Roles and permissions,Sign-in accounts,Second step,Last sign-in,Sign-ins in period,Cases,To review\r\n");
        foreach (var u in Users)
        {
            string[] fields =
            [
                u.Name, u.IsActive ? "Active" : "Disabled", u.RoleNames, u.Accounts, u.SecondStep,
                u.LastSignIn is { } at ? McmTime.ToLocal(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "Never",
                u.SignInsInPeriod.ToString(CultureInfo.InvariantCulture), u.Cases, u.Concerns,
            ];
            csv.AppendJoin(',', fields.Select(Reports.Csv.Field)).Append("\r\n");
        }
        csv.Append("\r\nWhen,Whose access,What,Changed by\r\n");
        foreach (var c in Changes)
        {
            string[] fields = [McmTime.ToLocal(c.At).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), c.UserName, c.What, c.By];
            csv.AppendJoin(',', fields.Select(Reports.Csv.Field)).Append("\r\n");
        }
        if (ChangesTruncated)
            csv.Append(Reports.Csv.Field($"Only the newest {AccessReviewLimits.Changes} changes are listed.")).Append("\r\n");
        return csv.ToString();
    }
}

/// <summary>One user in the access review, in plain words.</summary>
[CslaImplementProperties]
public partial class AccessReviewUserInfo : ReadOnlyBase<AccessReviewUserInfo>
{
    public partial Guid Id { get; private set; }
    public partial string Name { get; private set; }
    public partial bool IsActive { get; private set; }
    public partial string RoleNames { get; private set; }
    public partial string Accounts { get; private set; }
    public partial string SecondStep { get; private set; }
    public partial DateTimeOffset? LastSignIn { get; private set; }
    public partial int SignInsInPeriod { get; private set; }

    /// <summary>Open case assignments, for example "25-0217-01 (lead); 25-0301-02 (read only, closed)".</summary>
    public partial string Cases { get; private set; }

    /// <summary>What a reviewer should look at, joined with "; "; empty when nothing.</summary>
    public partial string Concerns { get; private set; }

    [FetchChild]
    private void FetchChild(AccessReviewUserData data)
    {
        LoadProperty(IdProperty, data.Id);
        LoadProperty(NameProperty, data.Name);
        LoadProperty(IsActiveProperty, data.IsActive);
        var roles = RoleChoices.All.Where(r => data.Roles.Contains(r.Value)).Select(r => r.Display).ToList();
        LoadProperty(RoleNamesProperty, roles.Count == 0 ? "None" : string.Join(", ", roles));
        LoadProperty(AccountsProperty, data.Providers.Count == 0 ? "None"
            : string.Join(", ", data.Providers.GroupBy(p => p).Select(g => ProviderName(g.Key) + (g.Count() > 1 ? $" ({g.Count()})" : ""))));
        // A reset removes every second step and reopens setup, so a reset user reads as new.
        LoadProperty(SecondStepProperty, data.SecondFactorSetupOpen ? "Not set up yet" : data.HasSecondFactor ? "Set up" : "None");
        LoadProperty(LastSignInProperty, data.LastSignIn);
        LoadProperty(SignInsInPeriodProperty, data.SignInsInPeriod);
        var cases = data.Assignments.Select(a =>
        {
            var notes = new List<string>();
            if (a.IsLead)
                notes.Add("lead");
            if (!a.CanEdit)
                notes.Add("read only");
            if (!a.CaseOpen)
                notes.Add("closed");
            return a.CaseNumber + (notes.Count > 0 ? $" ({string.Join(", ", notes)})" : "");
        }).ToList();
        if (data.HiddenAssignments > 0)
            cases.Add($"{data.HiddenAssignments} case{(data.HiddenAssignments == 1 ? "" : "s")} you can't see");
        LoadProperty(CasesProperty, string.Join("; ", cases));
        LoadProperty(ConcernsProperty, string.Join("; ", ConcernsFor(data, DateTimeOffset.UtcNow)));
    }

    /// <summary>What an access reviewer should check about a user.</summary>
    public static IEnumerable<string> ConcernsFor(AccessReviewUserData data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!data.IsActive)
        {
            if (data.Assignments.Count + data.HiddenAssignments > 0)
                yield return "Disabled, but still assigned to cases";
            yield break;
        }
        // Permissions (download, export) are stored with the roles but give no access on their own.
        if (!data.Roles.Any(r => r is not McmPermissions.Download and not McmPermissions.Export))
            yield return "No roles";
        if (data.Providers.Count == 0)
            yield return "No sign-in account";
        if (data.LastSignIn is null)
            yield return "Never signed in";
        else if (data.LastSignIn < now.AddDays(-AccessReview.IdleDays))
            yield return $"No sign-in for over {AccessReview.IdleDays} days";
        if (data.SecondFactorSetupOpen)
            yield return "Second step not set up";
    }

    public static string ProviderName(string provider) => provider switch
    {
        "microsoft" => "Microsoft",
        "google" => "Google",
        "apple" => "Apple",
        "development" => "Development",
        _ => provider,
    };
}

public partial class AccessReviewUserList : ReadOnlyListBase<AccessReviewUserList, AccessReviewUserInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<AccessReviewUserData> rows, [Inject] IChildDataPortal<AccessReviewUserInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}

/// <summary>One access change (ADM-10), in plain words.</summary>
[CslaImplementProperties]
public partial class AccessChangeInfo : ReadOnlyBase<AccessChangeInfo>
{
    public partial DateTimeOffset At { get; private set; }

    /// <summary>Who made the change: a user, or the database login for a change made outside the app.</summary>
    public partial string By { get; private set; }
    public partial Guid UserId { get; private set; }
    public partial string UserName { get; private set; }
    public partial string What { get; private set; }

    [FetchChild]
    private void FetchChild(AccessChangeData data)
    {
        LoadProperty(AtProperty, data.At);
        LoadProperty(ByProperty, data.ByName ?? "—");
        LoadProperty(UserIdProperty, data.UserId);
        LoadProperty(UserNameProperty, data.UserName);
        LoadProperty(WhatProperty, Describe(data.Kind, data.Value));
    }

    public static string Describe(string kind, string? value)
    {
        var role = RoleChoices.All.FirstOrDefault(r => r.Value == value).Display ?? value;
        var provider = value is null ? null : AccessReviewUserInfo.ProviderName(value);
        var step = value switch { "passkey" => "a passkey", "authenticator_app" => "an authenticator app", _ => "a second step" };
        return kind switch
        {
            "role-added" => $"Given {role}",
            "role-removed" => $"{role} removed",
            "account-added" => $"{provider} sign-in account added",
            "account-removed" => $"{provider} sign-in account removed",
            "second-step-added" => $"Added {step}",
            "second-step-removed" => $"Removed {step}",
            "user-added" => "User added",
            "disabled" => "Disabled",
            "enabled" => "Enabled again",
            "second-step-reset" => "Second step reset",
            _ => kind,
        };
    }
}

public partial class AccessChangeList : ReadOnlyListBase<AccessChangeList, AccessChangeInfo>
{
    [FetchChild]
    private async Task FetchChild(IReadOnlyList<AccessChangeData> rows, [Inject] IChildDataPortal<AccessChangeInfo> childPortal)
    {
        using (LoadListMode)
        {
            foreach (var row in rows)
                Add(await childPortal.FetchChildAsync(row));
        }
        IsReadOnly = true;
    }
}
