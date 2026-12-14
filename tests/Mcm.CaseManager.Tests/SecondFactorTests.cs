using System.Text;
using Csla;
using Dapper;
using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Mcm.CaseManager.Security;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The app's own second factor (SEC-1): passkeys and authenticator-app codes.</summary>
[TestClass]
public sealed class SecondFactorTests
{
    private const string McmTenant = "00000000-0000-0000-0000-00000000a0a0";

    [TestMethod]
    public void AuthenticatorCodesMatchRfc6238()
    {
        // RFC 6238 appendix B (SHA-1), last six digits.
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.AreEqual("287082", AuthenticatorCodes.CodeAt(secret, AuthenticatorCodes.StepAt(DateTimeOffset.FromUnixTimeSeconds(59))));
        Assert.AreEqual("081804", AuthenticatorCodes.CodeAt(secret, AuthenticatorCodes.StepAt(DateTimeOffset.FromUnixTimeSeconds(1111111109))));
        Assert.AreEqual("005924", AuthenticatorCodes.CodeAt(secret, AuthenticatorCodes.StepAt(DateTimeOffset.FromUnixTimeSeconds(1234567890))));

        // RFC 4648 Base32.
        Assert.AreEqual("MZXW6YTBOI", AuthenticatorCodes.ToBase32(Encoding.ASCII.GetBytes("foobar")));
        Assert.AreEqual("MZXW 6YTB OI", AuthenticatorCodes.Grouped("MZXW6YTBOI"));
    }

    [TestMethod]
    public void ACodeMatchesItsStepOrOneEitherSideOnly()
    {
        var secret = AuthenticatorCodes.NewSecret();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var step = AuthenticatorCodes.StepAt(now);
        Assert.AreEqual(step, AuthenticatorCodes.Match(secret, AuthenticatorCodes.CodeAt(secret, step), now));
        Assert.AreEqual(step - 1, AuthenticatorCodes.Match(secret, AuthenticatorCodes.CodeAt(secret, step - 1), now));
        Assert.AreEqual(step + 1, AuthenticatorCodes.Match(secret, AuthenticatorCodes.CodeAt(secret, step + 1), now));
        Assert.IsNull(AuthenticatorCodes.Match(secret, AuthenticatorCodes.CodeAt(secret, step - 2), now));
        Assert.IsNull(AuthenticatorCodes.Match(secret, AuthenticatorCodes.CodeAt(secret, step + 2), now));
        // Spaces and dashes are ignored; anything else isn't a code.
        var code = AuthenticatorCodes.CodeAt(secret, step);
        Assert.AreEqual(step, AuthenticatorCodes.Match(secret, $"{code[..3]} {code[3..]}", now));
        Assert.IsNull(AuthenticatorCodes.Match(secret, null, now));
        Assert.IsNull(AuthenticatorCodes.Match(secret, "12345", now));
        Assert.IsNull(AuthenticatorCodes.Match(secret, code + "0", now));

        var uri = AuthenticatorCodes.SetupUri("MCM Case Manager", "Rowan Example", Encoding.ASCII.GetBytes("foobar"));
        Assert.AreEqual("otpauth://totp/MCM%20Case%20Manager:Rowan%20Example?secret=MZXW6YTBOI&issuer=MCM%20Case%20Manager&algorithm=SHA1&digits=6&period=30", uri);
    }

    [TestMethod]
    public async Task OnlyMcmsOwnMicrosoftOrganizationSkipsTheSecondFactorWhileTheSettingIsOn()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var dal = TestDatabase.DalFor(null).SecondFactor;
        var options = new SecondFactorOptions { McmTenantId = McmTenant };
        var mcm = new ExternalAccount(SignInProviders.Microsoft, McmTenant + "/oid", McmTenant.ToUpperInvariant(), "volunteer@example.org", null);
        var otherTenant = new ExternalAccount(SignInProviders.Microsoft, "other/oid", "11111111-1111-1111-1111-111111111111", "volunteer@example.org", null);
        // A Google or Apple account can claim any email address; only the tenant id counts.
        var google = new ExternalAccount(SignInProviders.Google, "g-sub", McmTenant, "volunteer@example.org", null);

        Assert.IsFalse(await SecondFactor.IsRequiredAsync(mcm, options, dal));
        Assert.IsTrue(await SecondFactor.IsRequiredAsync(otherTenant, options, dal));
        Assert.IsTrue(await SecondFactor.IsRequiredAsync(google, options, dal));
        // Without MCM's tenant id configured, everyone gives the second factor.
        Assert.IsTrue(await SecondFactor.IsRequiredAsync(mcm, new SecondFactorOptions(), dal));

        // The setting turns the exception off (SEC-1), and on again.
        await using var host = HostFor(await SignInAsync(administrator));
        var settings = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
        Assert.IsTrue(settings.SkipSecondFactorForMcmTenant);
        settings.SkipSecondFactorForMcmTenant = false;
        settings = await settings.SaveAsync();
        try
        {
            Assert.IsTrue(await SecondFactor.IsRequiredAsync(mcm, options, dal));
            Assert.IsFalse((await host.GetDataPortal<SettingsEdit>().PortalFetchAsync()).SkipSecondFactorForMcmTenant);
        }
        finally
        {
            settings = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
            settings.SkipSecondFactorForMcmTenant = true;
            settings = await settings.SaveAsync();
        }
        Assert.IsFalse(await SecondFactor.IsRequiredAsync(mcm, options, dal));
    }

    [TestMethod]
    public async Task OnlyTheFirstSecondFactorCanBeAddedAtSignIn()
    {
        var userId = await TestData.CreateUserAsync("intake");
        var dal = TestDatabase.DalFor(userId).SecondFactor;
        Assert.AreEqual(0, (await dal.ListAsync(userId)).Count);

        var credentialId = Guid.NewGuid().ToByteArray();
        Assert.IsTrue(await dal.AddFirstPasskeyAsync(userId, "  Phone  ", credentialId, [1, 2, 3], 0));
        // Once there is one, another can't be added this way (whoever holds the provider account
        // can't add their own), not even a different kind.
        Assert.IsFalse(await dal.AddFirstPasskeyAsync(userId, "Laptop", Guid.NewGuid().ToByteArray(), [4, 5, 6], 0));
        Assert.IsFalse(await dal.AddFirstAuthenticatorAppAsync(userId, "App", [9, 9], 1));

        // Setting one up closes the setup; the Administrator's reset reopens it (tested below).
        Assert.IsFalse(await dal.IsSetupOpenAsync(userId));

        var list = await dal.ListAsync(userId);
        Assert.HasCount(1, list);
        Assert.AreEqual("Phone", list[0].Name);
        Assert.AreEqual(CredentialKinds.Passkey, list[0].Kind);

        var passkey = await dal.FindPasskeyAsync(credentialId);
        Assert.AreEqual(userId, passkey!.UserId);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, passkey.PublicKey);
        await dal.RecordPasskeyUseAsync(passkey.Id, 7);
        Assert.AreEqual(7, (await dal.FindPasskeyAsync(credentialId))!.SignCount);
        Assert.IsNull(await dal.FindPasskeyAsync(Guid.NewGuid().ToByteArray()));
    }

    [TestMethod]
    public async Task ASignInThatSkippedTheSecondFactorClosesItsSetup()
    {
        // An MCM Microsoft 365 user signs in without a second factor; a sign-in later with their
        // other (say, Google) account can't set one up: whoever holds that account isn't trusted.
        var administrator = await TestData.CreateUserAsync("administrator");
        var userId = await TestData.CreateUserAsync("intake");
        var dal = TestDatabase.DalFor(userId).SecondFactor;
        Assert.IsTrue(await dal.IsSetupOpenAsync(userId));
        await dal.CloseSetupAsync(userId);
        Assert.IsFalse(await dal.IsSetupOpenAsync(userId));
        Assert.IsFalse(await dal.AddFirstAuthenticatorAppAsync(userId, "App", [1], 1));
        Assert.IsFalse(await dal.AddFirstPasskeyAsync(userId, "Phone", Guid.NewGuid().ToByteArray(), [1], 0));

        // The Administrator opens it with a reset, even though there was nothing to remove.
        await using var host = HostFor(await SignInAsync(administrator));
        Assert.IsFalse((await host.GetDataPortal<UserEdit>().PortalFetchAsync(userId)).SecondFactorSetupOpen);
        await host.GetDataPortal<ResetSecondFactorCommand>().PortalExecuteAsync(userId);
        Assert.IsTrue((await host.GetDataPortal<UserEdit>().PortalFetchAsync(userId)).SecondFactorSetupOpen);
        Assert.IsTrue(await dal.AddFirstAuthenticatorAppAsync(userId, new string('x', 99) + "\U0001F600", [1], 1));
        // A long name is cut to 100, never between the halves of a character.
        Assert.AreEqual(new string('x', 99), (await dal.ListAsync(userId)).Single().Name);
    }

    [TestMethod]
    public async Task AnAuthenticatorCodeWorksOnceAndItsSecretStaysOutOfTheChangeLog()
    {
        var userId = await TestData.CreateUserAsync("intake");
        var dal = TestDatabase.DalFor(userId).SecondFactor;
        Assert.IsTrue(await dal.AddFirstAuthenticatorAppAsync(userId, "", [0xAB, 0xCD], 100));
        var app = (await dal.ListAuthenticatorAppsAsync(userId)).Single();
        CollectionAssert.AreEqual(new byte[] { 0xAB, 0xCD }, app.ProtectedSecret);
        Assert.AreEqual("Authenticator app", (await dal.ListAsync(userId)).Single().Name);

        // The setup's own code (step 100) can't be used again, nor an older one; a later one can, once.
        Assert.AreEqual(CodeAttemptResult.AlreadyUsed, await dal.TryCodeAsync(userId, _ => (app.Id, 100)));
        Assert.AreEqual(CodeAttemptResult.AlreadyUsed, await dal.TryCodeAsync(userId, _ => (app.Id, 99)));
        Assert.AreEqual(CodeAttemptResult.Accepted, await dal.TryCodeAsync(userId, _ => (app.Id, 101)));
        Assert.AreEqual(CodeAttemptResult.AlreadyUsed, await dal.TryCodeAsync(userId, _ => (app.Id, 101)));
        // Another user's app never matches for this user.
        var other = await TestData.CreateUserAsync("intake");
        Assert.AreEqual(CodeAttemptResult.Wrong, await TestDatabase.DalFor(other).SecondFactor.TryCodeAsync(other, _ => (app.Id, 200)));

        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var logged = (await s.Connection.QueryAsync<string>(s.Command(
            "SELECT new_values::text FROM audit.change_log WHERE table_name = 'mcm.user_credential' AND record_id = @id ORDER BY id",
            new { id = app.Id }))).ToList();
        await s.CommitAsync();
        Assert.IsNotEmpty(logged);
        // Logged as "(changed, not logged)", never the (encrypted) value itself.
        Assert.IsTrue(logged.All(v => !v.Contains("abcd", StringComparison.OrdinalIgnoreCase)), string.Join('\n', logged));
        Assert.IsTrue(logged[0].Contains("\"secret\": \"(changed, not logged)\"", StringComparison.Ordinal), logged[0]);
    }

    [TestMethod]
    public async Task FiveWrongCodesInAnHourLockCodesAndAlertTheAdministrators()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var userId = await TestData.CreateUserAsync("intake");
        var dal = TestDatabase.DalFor(userId).SecondFactor;
        var before = await AlertsAsync(administrator, AlertKinds.SecondFactorLockout, userId);

        Assert.IsTrue(await dal.AddFirstAuthenticatorAppAsync(userId, "App", [1], 1));
        var appId = (await dal.ListAsync(userId)).Single().Id;

        // Twenty wrong codes at once: only five are tried, however they're sent.
        var tried = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => dal.TryCodeAsync(userId, _ =>
        {
            Interlocked.Increment(ref tried);
            return null;
        })));
        Assert.AreEqual(SecondFactorDal.LockoutLimit, tried);
        Assert.AreEqual(SecondFactorDal.LockoutLimit - 1, results.Count(r => r == CodeAttemptResult.Wrong));
        Assert.AreEqual(1, results.Count(r => r == CodeAttemptResult.LockedOut));
        Assert.AreEqual(20 - SecondFactorDal.LockoutLimit, results.Count(r => r == CodeAttemptResult.RefusedWhileLocked));
        Assert.AreEqual(SecondFactorDal.LockoutLimit, await dal.RecentFailuresAsync(userId));
        // While locked, even the right code isn't accepted.
        Assert.AreEqual(CodeAttemptResult.RefusedWhileLocked, await dal.TryCodeAsync(userId, _ => (appId, 50)));
        // One alert, at the limit.
        Assert.AreEqual(before + 1, await AlertsAsync(administrator, AlertKinds.SecondFactorLockout, userId));

        // The Administrator's reset clears the count with the second step.
        await using var host = HostFor(await SignInAsync(administrator));
        await host.GetDataPortal<ResetSecondFactorCommand>().PortalExecuteAsync(userId);
        Assert.AreEqual(0, await dal.RecentFailuresAsync(userId));
    }

    [TestMethod]
    public async Task TheAdministratorResetsAUsersSecondFactorAndTheDirectorsHear()
    {
        var administrator = await TestData.CreateUserAsync("administrator");
        var director = await TestData.CreateUserAsync("director");
        var userId = await TestData.CreateUserAsync("intake");
        var dal = TestDatabase.DalFor(userId).SecondFactor;
        Assert.IsTrue(await dal.AddFirstPasskeyAsync(userId, "Phone", Guid.NewGuid().ToByteArray(), [1], 0));

        // The Administrator sees it by kind and name.
        await using var host = HostFor(await SignInAsync(administrator));
        var user = await host.GetDataPortal<UserEdit>().PortalFetchAsync(userId);
        Assert.HasCount(1, user.Credentials);
        Assert.AreEqual("Passkey", user.Credentials[0].KindName);
        Assert.AreEqual("Phone", user.Credentials[0].Name);

        // Nobody else can reset it, not even through the data layer.
        await using (var directorHost = HostFor(await SignInAsync(director)))
        {
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(
                async () => await directorHost.GetDataPortal<ResetSecondFactorCommand>().PortalExecuteAsync(userId));
        }
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await TestDatabase.DalFor(director).SecondFactor.ResetAsync(userId));

        var alertsBefore = await AlertsAsync(director, AlertKinds.SecondFactorReset, userId);
        await host.GetDataPortal<ResetSecondFactorCommand>().PortalExecuteAsync(userId);
        Assert.AreEqual(0, (await dal.ListAsync(userId)).Count);
        Assert.AreEqual(alertsBefore + 1, await AlertsAsync(director, AlertKinds.SecondFactorReset, userId));
        Assert.AreEqual(0, (await host.GetDataPortal<UserEdit>().PortalFetchAsync(userId)).Credentials.Count);

        // After the reset they set up a new one at their next sign-in.
        Assert.IsTrue(await dal.AddFirstAuthenticatorAppAsync(userId, "App", [7], 1));
    }

    private static async Task<int> AlertsAsync(Guid userId, string kind, Guid recordId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var n = await s.Connection.ExecuteScalarAsync<int>(s.Command(
            "SELECT count(*)::integer FROM mcm.alert WHERE user_id = @userId AND kind = @kind AND record_id = @recordId",
            new { userId, kind, recordId }));
        await s.CommitAsync();
        return n;
    }
}
