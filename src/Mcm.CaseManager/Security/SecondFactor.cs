using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Mcm.CaseManager.Security;

/// <summary>Deployment settings for the second factor.</summary>
public sealed class SecondFactorOptions
{
    /// <summary>
    /// MCM's Microsoft 365 organization (tenant) id, from Authentication:Microsoft:McmTenantId.
    /// Accounts in it skip the app's second factor while the setting is on (SEC-1). Matched
    /// against the tenant id in Microsoft's sign-in, never against an email domain.
    /// </summary>
    public string? McmTenantId { get; init; }

    public static SecondFactorOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var tenant = configuration["Authentication:Microsoft:McmTenantId"]?.Trim();
        return new SecondFactorOptions { McmTenantId = string.IsNullOrEmpty(tenant) ? null : tenant };
    }
}

/// <summary>
/// Passkey challenges already answered. The challenge travels in a protected cookie between the
/// options and the answer; this makes each one count once, so a captured answer (with its
/// cookies) can't be replayed for another session while the cookie is still valid. Kept in
/// memory: the app runs as one instance (Docker Compose, or Kubernetes with one replica and the
/// Recreate strategy), and a restart only drops challenges that expire within minutes anyway.
/// </summary>
public sealed class PasskeyChallenges(TimeProvider time)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    /// <summary>True the first time a challenge's state is seen; false after.</summary>
    public bool TryUse(string state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var now = time.GetUtcNow();
        foreach (var (key, at) in _used)
        {
            if (now - at > Keep)
                _used.TryRemove(key, out _);
        }
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(state)));
        return _used.TryAdd(hash, now);
    }
}

/// <summary>A provider sign-in of an active user that still needs the app's second factor.</summary>
public sealed record PendingSignIn(ExternalAccount Account, UserAccessData User, Guid LoginId);

/// <summary>What the second-factor page shows.</summary>
public sealed record SecondFactorStatus(PendingSignIn Pending, IReadOnlyList<CredentialData> Credentials, bool CodesLocked, bool SetupOpen)
{
    public bool HasPasskey => Credentials.Any(c => c.Kind == CredentialKinds.Passkey);

    public bool HasAuthenticatorApp => Credentials.Any(c => c.Kind == CredentialKinds.AuthenticatorApp);

    /// <summary>No second factor yet, and the setup is open (a new user, or after a reset).</summary>
    public bool NeedsSetup => Credentials.Count == 0 && SetupOpen;

    /// <summary>No second factor, and only the Administrator can open the setup.</summary>
    public bool SetupClosed => Credentials.Count == 0 && !SetupOpen;
}

/// <summary>
/// The app's own second factor (SEC-1). The provider sign-in leaves the person in the short-lived
/// external cookie; the app's own cookie is issued only after a passkey or an authenticator-app
/// code, so nothing else in the app is reachable before then. A user with neither registers one
/// here, the first time they sign in after approval; once they have one, only the Administrator
/// can reset it. Accounts in MCM's own Microsoft 365 organization skip this while the setting is
/// on, because MCM's Microsoft 365 already requires MFA.
/// </summary>
public static class SecondFactor
{
    public const string PagePath = "/sign-in/second-factor";
    public const string AuthenticatorPagePath = "/sign-in/second-factor/authenticator";
    public const string Issuer = "MCM Case Manager";

    private const string PasskeyStateCookie = "mcm.second-factor.passkey";
    private const string AppStateCookie = "mcm.second-factor.app";

    /// <summary>The provider sign-in waiting for the second factor, or null (none, or the user can't sign in).</summary>
    public static async Task<PendingSignIn?> GetPendingAsync(HttpContext http, McmEnvironment environment, NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(http);
        var account = await ExternalSignIn.GetAccountAsync(http, environment);
        if (account is null)
            return null;
        var system = PostgresDal.ForSystem(dataSource);
        var match = await system.Access.FindLoginAsync(account, http.RequestAborted);
        if (match is null)
            return null;
        var user = await system.Users.GetAccessAsync(match.UserId, http.RequestAborted);
        return user is { IsActive: true } ? new PendingSignIn(account, user, match.LoginId) : null;
    }

    /// <summary>SEC-1's exception: an account in MCM's own Microsoft 365 organization, while the setting is on.</summary>
    public static async Task<bool> IsRequiredAsync(ExternalAccount account, SecondFactorOptions options, ISecondFactorDal dal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(dal);
        if (!IsMcmTenantAccount(account, options))
            return true;
        return !await dal.SkipForMcmTenantAsync(ct);
    }

    public static bool IsMcmTenantAccount(ExternalAccount account, SecondFactorOptions options)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(options);
        return account.Provider == SignInProviders.Microsoft
            && options.McmTenantId is not null
            && string.Equals(account.TenantId, options.McmTenantId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The page's state: the pending sign-in, the user's second factors, and whether codes are locked.</summary>
    public static async Task<SecondFactorStatus?> GetStatusAsync(HttpContext http, McmEnvironment environment, NpgsqlDataSource dataSource)
    {
        var pending = await GetPendingAsync(http, environment, dataSource);
        if (pending is null)
            return null;
        var dal = PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor;
        var credentials = await dal.ListAsync(pending.User.Id, http.RequestAborted);
        var failures = await dal.RecentFailuresAsync(pending.User.Id, http.RequestAborted);
        var open = credentials.Count == 0 && await dal.IsSetupOpenAsync(pending.User.Id, http.RequestAborted);
        return new SecondFactorStatus(pending, credentials, failures >= SecondFactorDal.LockoutLimit, open);
    }

    /// <summary>The authenticator-app setup in progress (secret not yet stored), or null.</summary>
    public static byte[]? ReadAppSetup(HttpContext http, IDataProtectionProvider protection, Guid userId)
        => ReadState(http, protection, AppStateCookie, userId) is { } data ? Convert.FromBase64String(data) : null;

    public static void MapSecondFactorEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Starts an authenticator-app setup: a new secret, kept in a protected cookie until the
        // first code from the app confirms it.
        app.MapPost(AuthenticatorPagePath + "/start", async (HttpContext http, IAntiforgery antiforgery, McmEnvironment environment,
                NpgsqlDataSource dataSource, SecondFactorOptions options, IDataProtectionProvider protection) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                var (pending, error) = await PendingForSetupAsync(http, environment, dataSource, options);
                if (pending is null)
                    return error!;
                WriteState(http, protection, AppStateCookie, pending.User.Id, Convert.ToBase64String(AuthenticatorCodes.NewSecret()), TimeSpan.FromMinutes(15));
                return Results.LocalRedirect(AuthenticatorPagePath);
            })
            .AllowAnonymous();

        // Confirms the authenticator-app setup with the app's first code, stores it and signs in.
        app.MapPost(AuthenticatorPagePath + "/confirm", async (HttpContext http, [FromForm] string? code, [FromForm] string? name,
                McmEnvironment environment, NpgsqlDataSource dataSource, SecondFactorOptions options, IDataProtectionProvider protection) =>
            {
                var (pending, error) = await PendingForSetupAsync(http, environment, dataSource, options);
                if (pending is null)
                    return error!;
                var secret = ReadAppSetup(http, protection, pending.User.Id);
                if (secret is null)
                    return Results.LocalRedirect(PagePath + "?failed=expired");
                var step = AuthenticatorCodes.Match(secret, code, DateTimeOffset.UtcNow);
                if (step is null)
                    return Results.LocalRedirect(AuthenticatorPagePath + "?failed=code");

                var dal = PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor;
                var stored = SecretProtector(protection).Protect(secret);
                if (!await dal.AddFirstAuthenticatorAppAsync(pending.User.Id, name ?? string.Empty, stored, step.Value, http.RequestAborted))
                    return Results.LocalRedirect(PagePath);
                ClearState(http, AppStateCookie);
                await ExternalSignIn.SignInUserAsync(http, dataSource, pending.User, pending.Account.Provider, pending.LoginId, "new authenticator app");
                return Results.LocalRedirect("/");
            })
            .AllowAnonymous();

        // Signs in with a code from a registered authenticator app.
        app.MapPost(PagePath + "/code", async (HttpContext http, [FromForm] string? code,
                McmEnvironment environment, NpgsqlDataSource dataSource, SecondFactorOptions options, IDataProtectionProvider protection,
                ILogger<PendingSignIn> logger) =>
            {
                var pending = await GetPendingAsync(http, environment, dataSource);
                if (pending is null)
                    return Results.LocalRedirect("/sign-in");
                var user = PostgresDal.ForUser(dataSource, pending.User.Id, null);
                if (!await IsRequiredAsync(pending.Account, options, user.SecondFactor, http.RequestAborted))
                    return Results.LocalRedirect("/sign-in/complete");
                var now = DateTimeOffset.UtcNow;
                var secrets = SecretProtector(protection);
                var result = await user.SecondFactor.TryCodeAsync(pending.User.Id, apps =>
                {
                    foreach (var app in apps)
                    {
                        byte[] secret;
                        try
                        {
                            secret = secrets.Unprotect(app.ProtectedSecret);
                        }
                        catch (System.Security.Cryptography.CryptographicException)
                        {
                            // Its key is gone (for example a restore without the key rows): this app
                            // can't work until the Administrator resets the second step.
                            logger.LogWarning("Authenticator app {CredentialId} of user {UserId} can't be decrypted.", app.Id, pending.User.Id);
                            continue;
                        }
                        if (AuthenticatorCodes.Match(secret, code, now) is { } step)
                            return (app.Id, step);
                    }
                    return null;
                }, http.RequestAborted);

                switch (result)
                {
                    case CodeAttemptResult.Accepted:
                        await ExternalSignIn.SignInUserAsync(http, dataSource, pending.User, pending.Account.Provider, pending.LoginId, "authenticator app");
                        return Results.LocalRedirect("/");
                    case CodeAttemptResult.AlreadyUsed:
                        return Results.LocalRedirect(PagePath + "?failed=used");
                    case CodeAttemptResult.RefusedWhileLocked:
                        // Not compared, so not a wrong code.
                        return Results.LocalRedirect(PagePath + "?failed=locked");
                }
                await user.Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SecondFactorWrong, UserId: pending.User.Id,
                    Detail: $"{SignInProviders.DisplayName(pending.Account.Provider)}; {DeviceDescription.From(http.Request.Headers.UserAgent)}{(result == CodeAttemptResult.LockedOut ? "; locked" : string.Empty)}"),
                    http.RequestAborted);
                return Results.LocalRedirect(PagePath + (result == CodeAttemptResult.LockedOut ? "?failed=locked" : "?failed=code"));
            })
            .AllowAnonymous();

        // Passkeys: the page's script asks for options, has the browser make or use the passkey,
        // and posts the browser's answer back. The options wait in a protected cookie meanwhile.
        app.MapPost(PagePath + "/passkey/register-options", async (HttpContext http, IAntiforgery antiforgery, McmEnvironment environment,
                NpgsqlDataSource dataSource, SecondFactorOptions options, IDataProtectionProvider protection) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                var (pending, _) = await PendingForSetupAsync(http, environment, dataSource, options);
                if (pending is null)
                    return Results.Json(new { redirect = PagePath }, statusCode: StatusCodes.Status409Conflict);
                var creation = CreateFido2(http.Request).RequestNewCredential(new RequestNewCredentialParams
                {
                    User = new Fido2User
                    {
                        Id = pending.User.Id.ToByteArray(),
                        Name = pending.User.DisplayName,
                        DisplayName = pending.User.DisplayName,
                    },
                    ExcludeCredentials = [],
                    AuthenticatorSelection = new AuthenticatorSelection
                    {
                        ResidentKey = ResidentKeyRequirement.Preferred,
                        UserVerification = UserVerificationRequirement.Preferred,
                    },
                    AttestationPreference = AttestationConveyancePreference.None,
                });
                var json = creation.ToJson();
                WriteState(http, protection, PasskeyStateCookie, pending.User.Id, "register:" + json, TimeSpan.FromMinutes(5));
                return Results.Content(json, "application/json");
            })
            .AllowAnonymous();

        app.MapPost(PagePath + "/passkey/register", async (HttpContext http, IAntiforgery antiforgery, McmEnvironment environment,
                NpgsqlDataSource dataSource, SecondFactorOptions options, IDataProtectionProvider protection, PasskeyChallenges challenges,
                ILogger<PendingSignIn> logger) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                var (pending, _) = await PendingForSetupAsync(http, environment, dataSource, options);
                if (pending is null)
                    return Results.Json(new { redirect = PagePath }, statusCode: StatusCodes.Status409Conflict);
                var state = ReadState(http, protection, PasskeyStateCookie, pending.User.Id);
                if (state is null || !state.StartsWith("register:", StringComparison.Ordinal) || !challenges.TryUse(state))
                    return Problem("The passkey setup took too long. Try again.");
                ClearState(http, PasskeyStateCookie);

                var body = await ReadBodyAsync<PasskeyRegistration>(http);
                if (body?.Credential is null)
                    return Problem("The browser didn't send a passkey. Try again.");
                var dal = PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor;
                RegisteredPublicKeyCredential credential;
                try
                {
                    credential = await CreateFido2(http.Request).MakeNewCredentialAsync(new MakeNewCredentialParams
                    {
                        AttestationResponse = body.Credential,
                        OriginalOptions = CredentialCreateOptions.FromJson(state["register:".Length..]),
                        IsCredentialIdUniqueToUserCallback = async (args, ct) => await dal.FindPasskeyAsync(args.CredentialId, ct) is null,
                    }, http.RequestAborted);
                }
                catch (Fido2VerificationException ex)
                {
                    // The code, never the message (SEC-8: logs hold no free text).
                    logger.LogInformation("Passkey registration refused for user {UserId}: {Reason}", pending.User.Id, ex.Code);
                    return Problem("That passkey couldn't be set up. Try again.");
                }
                if (!await dal.AddFirstPasskeyAsync(pending.User.Id, body.Name ?? string.Empty, credential.Id, credential.PublicKey, credential.SignCount, http.RequestAborted))
                    return Results.Json(new { redirect = PagePath }, statusCode: StatusCodes.Status409Conflict);
                await ExternalSignIn.SignInUserAsync(http, dataSource, pending.User, pending.Account.Provider, pending.LoginId, "new passkey");
                return Results.Json(new { redirect = "/" });
            })
            .AllowAnonymous();

        app.MapPost(PagePath + "/passkey/options", async (HttpContext http, IAntiforgery antiforgery, McmEnvironment environment,
                NpgsqlDataSource dataSource, IDataProtectionProvider protection) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                var pending = await GetPendingAsync(http, environment, dataSource);
                if (pending is null)
                    return Results.Json(new { redirect = "/sign-in" }, statusCode: StatusCodes.Status409Conflict);
                var passkeys = (await PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor.ListAsync(pending.User.Id, http.RequestAborted))
                    .Where(c => c.Kind == CredentialKinds.Passkey && c.CredentialId is not null)
                    .Select(c => new PublicKeyCredentialDescriptor(c.CredentialId!))
                    .ToList();
                if (passkeys.Count == 0)
                    return Problem("You have no passkey yet.");
                var assertion = CreateFido2(http.Request).GetAssertionOptions(new GetAssertionOptionsParams
                {
                    AllowedCredentials = passkeys,
                    UserVerification = UserVerificationRequirement.Preferred,
                });
                var json = assertion.ToJson();
                WriteState(http, protection, PasskeyStateCookie, pending.User.Id, "assert:" + json, TimeSpan.FromMinutes(5));
                return Results.Content(json, "application/json");
            })
            .AllowAnonymous();

        app.MapPost(PagePath + "/passkey", async (HttpContext http, IAntiforgery antiforgery, McmEnvironment environment,
                NpgsqlDataSource dataSource, IDataProtectionProvider protection, PasskeyChallenges challenges, ILogger<PendingSignIn> logger) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                var pending = await GetPendingAsync(http, environment, dataSource);
                if (pending is null)
                    return Results.Json(new { redirect = "/sign-in" }, statusCode: StatusCodes.Status409Conflict);
                var state = ReadState(http, protection, PasskeyStateCookie, pending.User.Id);
                if (state is null || !state.StartsWith("assert:", StringComparison.Ordinal) || !challenges.TryUse(state))
                    return Problem("That took too long. Try again.");
                ClearState(http, PasskeyStateCookie);

                var response = await ReadBodyAsync<AuthenticatorAssertionRawResponse>(http);
                if (response?.RawId is null)
                    return Problem("The browser didn't send a passkey. Try again.");
                var dal = PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor;
                var stored = await dal.FindPasskeyAsync(response.RawId, http.RequestAborted);
                // Only one of this user's own passkeys counts.
                if (stored is null || stored.UserId != pending.User.Id)
                    return Problem("That passkey isn't registered for you.");
                VerifyAssertionResult result;
                try
                {
                    result = await CreateFido2(http.Request).MakeAssertionAsync(new MakeAssertionParams
                    {
                        AssertionResponse = response,
                        OriginalOptions = AssertionOptions.FromJson(state["assert:".Length..]),
                        StoredPublicKey = stored.PublicKey,
                        StoredSignatureCounter = (uint)stored.SignCount,
                        IsUserHandleOwnerOfCredentialIdCallback = (args, _) =>
                            Task.FromResult(args.UserHandle is null || args.UserHandle.AsSpan().SequenceEqual(pending.User.Id.ToByteArray())),
                    }, http.RequestAborted);
                }
                catch (Fido2VerificationException ex)
                {
                    logger.LogInformation("Passkey refused for user {UserId}: {Reason}", pending.User.Id, ex.Code);
                    return Problem("That passkey didn't work. Try again.");
                }
                await dal.RecordPasskeyUseAsync(stored.Id, result.SignCount, http.RequestAborted);
                await ExternalSignIn.SignInUserAsync(http, dataSource, pending.User, pending.Account.Provider, pending.LoginId, "passkey");
                return Results.Json(new { redirect = "/" });
            })
            .AllowAnonymous();
    }

    /// <summary>A pending sign-in that may register its first second factor: required, and none yet.</summary>
    private static async Task<(PendingSignIn? Pending, IResult? Error)> PendingForSetupAsync(
        HttpContext http, McmEnvironment environment, NpgsqlDataSource dataSource, SecondFactorOptions options)
    {
        var pending = await GetPendingAsync(http, environment, dataSource);
        if (pending is null)
            return (null, Results.LocalRedirect("/sign-in"));
        var dal = PostgresDal.ForUser(dataSource, pending.User.Id, null).SecondFactor;
        if (!await IsRequiredAsync(pending.Account, options, dal, http.RequestAborted))
            return (null, Results.LocalRedirect("/sign-in/complete"));
        // Setup is open only for a new user and after the Administrator's reset; otherwise
        // whoever held one of the user's provider accounts could add their own second factor.
        if ((await dal.ListAsync(pending.User.Id, http.RequestAborted)).Count > 0 || !await dal.IsSetupOpenAsync(pending.User.Id, http.RequestAborted))
            return (null, Results.LocalRedirect(PagePath));
        return (pending, null);
    }

    /// <summary>
    /// The relying party is the site the browser is on: its host name and origin, as the
    /// reverse proxy forwards them (ASPNETCORE_FORWARDEDHEADERS_ENABLED). A passkey made for one
    /// host name works only there.
    /// </summary>
    private static Fido2 CreateFido2(HttpRequest request)
        => new(new Fido2Configuration
        {
            RPID = request.Host.Host,
            RPName = Issuer,
            Origins = new HashSet<string>(StringComparer.Ordinal) { $"{request.Scheme}://{request.Host.Value}" },
        }, null);

    private static IDataProtector SecretProtector(IDataProtectionProvider protection)
        => protection.CreateProtector("Mcm.SecondFactor.AuthenticatorSecret.v1");

    private static ITimeLimitedDataProtector StateProtector(IDataProtectionProvider protection, string cookie)
        => protection.CreateProtector("Mcm.SecondFactor.State.v1", cookie).ToTimeLimitedDataProtector();

    private static void WriteState(HttpContext http, IDataProtectionProvider protection, string cookie, Guid userId, string data, TimeSpan life)
    {
        var value = StateProtector(protection, cookie).Protect($"{userId:N}|{data}", life);
        http.Response.Cookies.Append(cookie, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/sign-in",
            MaxAge = life,
        });
    }

    private static string? ReadState(HttpContext http, IDataProtectionProvider protection, string cookie, Guid userId)
    {
        if (!http.Request.Cookies.TryGetValue(cookie, out var value) || string.IsNullOrEmpty(value))
            return null;
        try
        {
            var text = StateProtector(protection, cookie).Unprotect(value);
            var prefix = $"{userId:N}|";
            // State belongs to the user it was made for, never to another sign-in in this browser.
            return text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static void ClearState(HttpContext http, string cookie)
        => http.Response.Cookies.Delete(cookie, new CookieOptions { Path = "/sign-in" });

    private static async Task<T?> ReadBodyAsync<T>(HttpContext http)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, JsonOptions, http.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static IResult Problem(string message) => Results.Json(new { message }, statusCode: StatusCodes.Status400BadRequest);


    private sealed class PasskeyRegistration
    {
        public string? Name { get; set; }

        public AuthenticatorAttestationRawResponse? Credential { get; set; }
    }
}
