using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Sign-in accounts (ADM-2, ADM-9), access codes (ADM-6), requests and approval (ADM-5, ADM-7),
/// roles from the database (ADM-8) and access-change alerts (ADM-10).
/// </summary>
[TestClass]
public sealed class AccessTests
{
    private static ExternalAccount NewAccount(string provider = SignInProviders.Google, string? name = "Rowan Example")
        => new(provider, "sub-" + Guid.NewGuid().ToString("N"), null, "rowan@example.org", name);

    private static async Task<string> MakeCodeAsync(Guid administrator, string madeFor = "Rowan Example")
    {
        await using var host = HostFor(await SignInAsync(administrator));
        var command = await host.GetDataPortal<CreateAccessCodeCommand>().PortalExecuteAsync(madeFor);
        Assert.IsTrue(AccessCodes.LooksValid(command.Code));
        return command.Code;
    }

    private static async Task<int> UnreadAlertsAsync(Guid userId, string kind)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var n = await s.Connection.ExecuteScalarAsync<int>(s.Command(
            "SELECT count(*)::integer FROM mcm.alert WHERE user_id = @userId AND kind = @kind AND read_at IS NULL", new { userId, kind }));
        await s.CommitAsync();
        return n;
    }

    [TestMethod]
    public void CodesAreReadableAndCompareWithoutCaseSpacesOrDashes()
    {
        var code = AccessCodes.Generate();
        Assert.MatchesRegex("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", code);
        Assert.DoesNotMatchRegex("[01OIL]", code);
        CollectionAssert.AreEqual(AccessCodes.Hash(code), AccessCodes.Hash(" " + code.ToLowerInvariant().Replace("-", " ", StringComparison.Ordinal)));
        Assert.IsFalse(AccessCodes.LooksValid("ABCD-EFGH-2345-678O"));
    }

    [TestMethod]
    public async Task AnApprovedRequestBecomesAUserWhoSignsInWithThatAccountOnly()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var system = TestDatabase.DalFor(null).Access;
        var account = NewAccount();

        // An unknown account has no user and no request yet.
        Assert.IsNull(await system.FindLoginAsync(account));
        Assert.AreEqual(AccessRequestState.None, await system.GetRequestStateAsync(account.Provider, account.Subject));

        var code = await MakeCodeAsync(administrator);
        Assert.AreEqual(AccessRequestResult.Submitted,
            await system.SubmitRequestAsync(account, "Rowan Example", AccessCodes.Hash(code)));
        Assert.AreEqual(AccessRequestState.Pending, await system.GetRequestStateAsync(account.Provider, account.Subject));

        // A code works once (ADM-6), also for another account.
        var other = NewAccount();
        Assert.AreEqual(AccessRequestResult.WrongCode, await system.SubmitRequestAsync(other, "Someone Else", AccessCodes.Hash(code)));

        await using var host = HostFor(await SignInAsync(administrator));
        var requests = await host.GetDataPortal<AccessRequestList>().PortalFetchAsync();
        var request = requests.Single(r => r.IsPending && r.NameEntered == "Rowan Example" && r.ReportedEmail == account.Email
            && r.CodeMadeFor == "Rowan Example" && r.RequestedAt > DateTime.UtcNow.AddMinutes(-5));

        var directorAlertsBefore = await UnreadAlertsAsync(director, AlertKinds.AccessChange);
        var approval = await host.GetDataPortal<AccessApprovalEdit>().PortalCreateAsync(request.Id);
        Assert.AreEqual("Rowan Example", approval.DisplayName);
        approval.NoticeEmail = "notices@example.org";
        approval.SetRole("intake", true);
        approval.SetRole("download", true);
        approval = await approval.SaveAsync();
        var userId = approval.UserId!.Value;

        // The account now signs in as that user, with roles from the database only (ADM-8).
        var match = await system.FindLoginAsync(account);
        Assert.AreEqual(userId, match!.UserId);
        Assert.IsTrue(match.IsActive);
        var access = await TestDatabase.DalFor(null).Users.GetAccessAsync(userId);
        CollectionAssert.AreEquivalent(new[] { "download", "intake" }, access!.Roles.ToArray());

        // Directors are alerted (ADM-10).
        Assert.AreEqual(directorAlertsBefore + 1, await UnreadAlertsAsync(director, AlertKinds.AccessChange));

        // The same account can't be approved twice, and a new request isn't made for it.
        Assert.AreEqual(AccessRequestState.HasAccess, await system.GetRequestStateAsync(account.Provider, account.Subject));
        Assert.AreEqual(AccessRequestResult.HasAccess,
            await system.SubmitRequestAsync(account, "Rowan Example", AccessCodes.Hash(await MakeCodeAsync(administrator))));
        await Assert.ThrowsExactlyAsync<DataPortalException>(
            async () => await host.GetDataPortal<AccessApprovalEdit>().PortalCreateAsync(request.Id));
    }

    [TestMethod]
    public async Task ANewDeploymentsFirstAdministratorCodeWorksOnceAndOnlyWhileThereIsNone()
    {
        // A fresh database with no users at all, as on a new deployment.
        const string database = "mcm_first_admin";
        await TestDatabase.BootstrapAsync(TestDatabase.AdminConnectionString, database, "test", createRoles: false);
        await new Mcm.CaseManager.Dal.Postgres.MigrationRunner(
            TestDatabase.ConnectionStringFor(database, "mcm_owner", TestDatabase.OwnerPassword),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Mcm.CaseManager.Dal.Postgres.MigrationRunner>.Instance).RunAsync();
        await using var dataSource = Npgsql.NpgsqlDataSource.Create(TestDatabase.ConnectionStringFor(database, "mcm_app", TestDatabase.AppPassword));
        var dal = Mcm.CaseManager.Dal.Postgres.PostgresDal.ForSystem(dataSource).Access;

        var code = AccessCodes.Generate();
        await dal.CreateFirstAdministratorCodeAsync("Deploying Volunteer", AccessCodes.Hash(code));
        var account = NewAccount();
        Assert.AreEqual(AccessRequestResult.ApprovedAsFirstAdministrator,
            await dal.SubmitRequestAsync(account, "Deploying Volunteer", AccessCodes.Hash(code)));
        var match = await dal.FindLoginAsync(account);
        Assert.IsTrue(match!.IsActive);
        var roles = (await Mcm.CaseManager.Dal.Postgres.PostgresDal.ForSystem(dataSource).Users.GetAccessAsync(match.UserId))!.Roles;
        CollectionAssert.AreEqual(new[] { "administrator" }, roles.ToArray());

        // Now there is an Administrator: no more first-administrator codes.
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () =>
            await dal.CreateFirstAdministratorCodeAsync("Someone Else", AccessCodes.Hash(AccessCodes.Generate())));
    }

    [TestMethod]
    public async Task AFirstAdministratorCodeIsAnOrdinaryCodeOnceAnAdministratorExists()
    {
        await TestData.CreateUserAsync("administrator");
        var code = AccessCodes.Generate();
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.access_code (code_hash, made_for, first_administrator, expires_at)
                VALUES (@hash, 'Late Code', true, now() + interval '1 day')
                """, new { hash = AccessCodes.Hash(code) }));
            await s.CommitAsync();
        }
        var system = TestDatabase.DalFor(null).Access;
        var account = NewAccount();
        Assert.AreEqual(AccessRequestResult.Submitted, await system.SubmitRequestAsync(account, "Late Code", AccessCodes.Hash(code)));
        Assert.IsNull(await system.FindLoginAsync(account));
        Assert.AreEqual(AccessRequestState.Pending, await system.GetRequestStateAsync(account.Provider, account.Subject));
    }

    [TestMethod]
    public async Task FiveWrongCodesInAnHourLockTheAccountOutAndAlertTheAdministrator()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var system = TestDatabase.DalFor(null).Access;
        var account = NewAccount(SignInProviders.Microsoft);
        var before = await UnreadAlertsAsync(administrator, AlertKinds.AccessLockout);

        for (var i = 0; i < 4; i++)
            Assert.AreEqual(AccessRequestResult.WrongCode, await system.SubmitRequestAsync(account, "Guesser", AccessCodes.Hash(AccessCodes.Generate())));
        Assert.AreEqual(AccessRequestResult.LockedOut, await system.SubmitRequestAsync(account, "Guesser", AccessCodes.Hash(AccessCodes.Generate())));
        Assert.AreEqual(AccessRequestState.LockedOut, await system.GetRequestStateAsync(account.Provider, account.Subject));
        Assert.AreEqual(before + 1, await UnreadAlertsAsync(administrator, AlertKinds.AccessLockout));

        // Even a good code is refused while locked out.
        var code = await MakeCodeAsync(administrator, "Guesser");
        Assert.AreEqual(AccessRequestResult.LockedOut, await system.SubmitRequestAsync(account, "Guesser", AccessCodes.Hash(code)));
        Assert.AreEqual(before + 1, await UnreadAlertsAsync(administrator, AlertKinds.AccessLockout), "one alert per lockout");
    }

    [TestMethod]
    public async Task WithdrawnAndExpiredCodesDontWork()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var system = TestDatabase.DalFor(null).Access;

        var withdrawn = await MakeCodeAsync(administrator, "Withdrawn Person");
        await using (var host = HostFor(await SignInAsync(administrator)))
        {
            var codes = await host.GetDataPortal<AccessCodeList>().PortalFetchAsync();
            var row = codes.First(c => c.MadeFor == "Withdrawn Person" && c.CanRevoke);
            await host.GetDataPortal<RevokeAccessCodeCommand>().PortalExecuteAsync(row.Id);
        }
        Assert.AreEqual(AccessRequestResult.WrongCode, await system.SubmitRequestAsync(NewAccount(), "Withdrawn Person", AccessCodes.Hash(withdrawn)));

        var expired = await MakeCodeAsync(administrator, "Expired Person");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "UPDATE mcm.access_code SET expires_at = now() - interval '1 minute' WHERE code_hash = @hash",
                new { hash = AccessCodes.Hash(expired) }));
            await s.CommitAsync();
        }
        Assert.AreEqual(AccessRequestResult.WrongCode, await system.SubmitRequestAsync(NewAccount(), "Expired Person", AccessCodes.Hash(expired)));
    }

    [TestMethod]
    public async Task ASecondAccountJoinsAnExistingUserAndCanBeRemoved()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var existing = await TestData.CreateUserAsync("case_worker");
        var system = TestDatabase.DalFor(null).Access;
        var account = NewAccount(SignInProviders.Apple, name: null);

        var code = await MakeCodeAsync(administrator, "Case Worker's phone");
        Assert.AreEqual(AccessRequestResult.Submitted, await system.SubmitRequestAsync(account, "Case Worker", AccessCodes.Hash(code)));

        await using var host = HostFor(await SignInAsync(administrator));
        var request = (await host.GetDataPortal<AccessRequestList>().PortalFetchAsync()).Single(r => r.IsPending && r.CodeMadeFor == "Case Worker's phone");
        var approval = await host.GetDataPortal<AccessApprovalEdit>().PortalCreateAsync(request.Id);
        // A phone-number account reports no real email: that doesn't matter when adding to an existing user.
        approval.NoticeEmail = "+15551234567";
        Assert.IsFalse(approval.IsSavable);
        approval.ExistingUserId = existing;
        approval.DisplayName = null;   // not needed when adding to an existing user
        Assert.IsTrue(approval.IsSavable, string.Join("; ", approval.BrokenRulesCollection.Select(b => b.Description)));
        approval = await approval.SaveAsync();
        Assert.AreEqual(existing, approval.UserId);
        var loginMatch = (await system.FindLoginAsync(account))!;
        Assert.AreEqual(existing, loginMatch.UserId);
        Assert.IsNotNull(await TestDatabase.DalFor(null).Users.GetAccessAsync(existing, loginMatch.LoginId));

        // The Administrator removes the account, and changes roles: both alert the Directors.
        var before = await UnreadAlertsAsync(director, AlertKinds.AccessChange);
        var user = await host.GetDataPortal<UserEdit>().PortalFetchAsync(existing);
        var login = user.Logins.Single();
        Assert.AreEqual(SignInProviders.Apple, login.Provider);
        user.ToggleRemoveLogin(login.Id);
        user.SetRole("director", true);
        user = await user.SaveAsync();
        Assert.AreEqual(0, user.Logins.Count);
        Assert.IsNull(await system.FindLoginAsync(account));
        // A session signed in with the removed account ends (ADM-9); the user's other sessions don't.
        Assert.IsNull(await TestDatabase.DalFor(null).Users.GetAccessAsync(existing, loginMatch.LoginId));
        Assert.IsNotNull(await TestDatabase.DalFor(null).Users.GetAccessAsync(existing, (Guid?)null));
        Assert.AreEqual(before + 1, await UnreadAlertsAsync(director, AlertKinds.AccessChange));
        CollectionAssert.AreEquivalent(new[] { "case_worker", "director" },
            (await TestDatabase.DalFor(null).Users.GetAccessAsync(existing))!.Roles.ToArray());
    }

    [TestMethod]
    public async Task DisablingAUserStopsTheirSignInAndOnlyAnAdministratorManagesAccess()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var target = await TestData.CreateUserAsync("intake");

        await using (var host = HostFor(await SignInAsync(administrator)))
        {
            var user = await host.GetDataPortal<UserEdit>().PortalFetchAsync(target);
            user.IsActive = false;
            user = await user.SaveAsync();
            Assert.IsFalse(user.IsActive);

            // An Administrator can't lock themselves out: not by their role, nor by their last account.
            var self = await host.GetDataPortal<UserEdit>().PortalFetchAsync(administrator);
            self.SetRole("administrator", false);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await self.SaveAsync());
            await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
            {
                await s.Connection.ExecuteAsync(s.Command(
                    "INSERT INTO mcm.user_login (user_id, provider, subject) VALUES (@administrator, 'google', @subject)",
                    new { administrator, subject = "sub-" + Guid.NewGuid().ToString("N") }));
                await s.CommitAsync();
            }
            self = await host.GetDataPortal<UserEdit>().PortalFetchAsync(administrator);
            self.ToggleRemoveLogin(self.Logins.Single().Id);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await self.SaveAsync());
        }
        Assert.IsFalse((await TestDatabase.DalFor(null).Users.GetAccessAsync(target))!.IsActive);

        // A Director (or anyone else) can't manage users or codes, in the business layer or in SQL.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () => await host.GetDataPortal<UserList>().PortalFetchAsync());
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () => await host.GetDataPortal<CreateAccessCodeCommand>().PortalExecuteAsync("Anyone"));
        }
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () =>
            await TestDatabase.DalFor(director).Access.CreateCodeAsync("Anyone", AccessCodes.Hash(AccessCodes.Generate())));
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () =>
            await TestDatabase.DalFor(director).Access.ListRequestsAsync());

        // Alerts are each user's own.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var alerts = await host.GetDataPortal<AlertList>().PortalFetchAsync();
            Assert.IsTrue(alerts.Any(a => a.IsUnread && a.RecordId == target), "the Director sees the access change");
            var alert = alerts.First(a => a.IsUnread && a.RecordId == target);
            await host.GetDataPortal<MarkAlertReadCommand>().PortalExecuteAsync(alert.Id);
            Assert.IsFalse((await host.GetDataPortal<AlertList>().PortalFetchAsync()).Single(a => a.Id == alert.Id).IsUnread);
        }
        // Someone else sees none of the Director's alerts.
        var intake = await TestData.CreateUserAsync("intake");
        await using (var host = HostFor(await SignInAsync(intake)))
            Assert.AreEqual(0, (await host.GetDataPortal<AlertList>().PortalFetchAsync()).Count);
    }
}
