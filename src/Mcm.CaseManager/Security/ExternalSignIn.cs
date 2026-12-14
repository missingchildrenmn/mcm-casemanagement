using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Mcm.CaseManager.Security;

/// <summary>
/// Sign-in with Microsoft, Google and Apple accounts (ADM-2). A provider only identifies the
/// person: its sign-in lands in a short-lived "external" cookie holding the provider, the
/// account's permanent id and what the provider reported. /sign-in/complete then looks the
/// account up; a known account of an active user is signed in to the app's own cookie, and an
/// unknown one sees only the request-for-access page (ADM-5). Roles never come from a provider.
/// A known account gives its second factor (SecondFactor, SEC-1) before the app's cookie is issued.
/// Each provider is turned on by its settings (Authentication:Microsoft:ClientId, ...); see
/// deploy/runbooks for registering the apps.
/// </summary>
public static class ExternalSignIn
{
    public const string Scheme = "mcm.external";

    /// <summary>Claim types in the external cookie.</summary>
    public const string ProviderClaim = "mcm:provider";
    public const string SubjectClaim = "mcm:subject";
    public const string TenantClaim = "mcm:tenant";
    public const string EmailClaim = "mcm:email";
    public const string NameClaim = "mcm:name";

    /// <summary>Microsoft's tenant for personal accounts (outlook.com, hotmail.com, ...).</summary>
    public const string MicrosoftConsumerTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";

    public static AuthenticationBuilder AddMcmExternalSignIn(this AuthenticationBuilder auth, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(configuration);

        auth.AddCookie(Scheme, options =>
        {
            options.Cookie.Name = "mcm.external";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = isDevelopment ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SlidingExpiration = false;
            options.LoginPath = "/sign-in";
        });

        var microsoft = configuration.GetSection("Authentication:Microsoft");
        if (!string.IsNullOrWhiteSpace(microsoft["ClientId"]))
        {
            auth.AddOpenIdConnect(SignInProviders.Microsoft, "Microsoft", options =>
            {
                Common(options, microsoft);
                // "common": any Microsoft account, personal, work or school, from any organization (ADM-2).
                options.Authority = "https://login.microsoftonline.com/common/v2.0";
                // Each organization signs with its own issuer; accept any Microsoft tenant's.
                options.TokenValidationParameters.IssuerValidator = MicrosoftIssuer;
            });
        }

        var google = configuration.GetSection("Authentication:Google");
        if (!string.IsNullOrWhiteSpace(google["ClientId"]))
        {
            auth.AddOpenIdConnect(SignInProviders.Google, "Google", options =>
            {
                Common(options, google);
                options.Authority = "https://accounts.google.com";
            });
        }

        var apple = configuration.GetSection("Authentication:Apple");
        // Apple needs all four settings; with any missing it stays off rather than failing mid-sign-in.
        if (new[] { "ClientId", "TeamId", "KeyId", "PrivateKey" }.All(k => !string.IsNullOrWhiteSpace(apple[k])))
        {
            auth.AddOpenIdConnect(SignInProviders.Apple, "Apple", options =>
            {
                Common(options, apple);
                options.Authority = "https://appleid.apple.com";
                // Apple posts the result back when email or name is asked for.
                options.ResponseMode = OpenIdConnectResponseMode.FormPost;
                options.Scope.Remove("profile");
                options.Scope.Add("name");
                // Apple's client secret is a short-lived token signed with MCM's Apple key.
                options.Events.OnAuthorizationCodeReceived = context =>
                {
                    context.TokenEndpointRequest!.ClientSecret = AppleClientSecret(apple);
                    return Task.CompletedTask;
                };
            });
        }

        return auth;
    }

    private static void Common(OpenIdConnectOptions options, IConfigurationSection section)
    {
        options.SignInScheme = Scheme;
        options.ClientId = section["ClientId"];
        options.ClientSecret = section["ClientSecret"];
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.CallbackPath = "/signin-" + section.Key.ToLowerInvariant();
        options.Events.OnTokenValidated = context =>
        {
            var provider = section.Key.ToLowerInvariant();
            // Apple sends the name only once, in a "user" form field next to the token, never in it.
            var appleName = provider == SignInProviders.Apple ? AppleName(context.ProtocolMessage?.GetParameter("user")) : null;
            context.Principal = ToExternalPrincipal(provider, context.Principal!, appleName);
            return Task.CompletedTask;
        };
        // A cancelled or failed provider sign-in goes back to the sign-in page, never to an error page.
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/sign-in?failed=provider");
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// The external cookie's principal: provider and permanent account id (ADM-2), plus the
    /// tenant (Microsoft), email and name as reported. Microsoft's permanent id is the tenant and
    /// object id together ("oid" stays the same across apps); the others use "sub".
    /// </summary>
    public static ClaimsPrincipal ToExternalPrincipal(string provider, ClaimsPrincipal tokenPrincipal, string? reportedName = null)
    {
        ArgumentNullException.ThrowIfNull(tokenPrincipal);
        string? Claim(string type) => tokenPrincipal.FindFirst(type)?.Value;
        var tenant = provider == SignInProviders.Microsoft ? Claim("tid") : null;
        var subject = provider == SignInProviders.Microsoft && tenant is not null && Claim("oid") is { } oid
            ? $"{tenant}/{oid}"
            : Claim("sub");
        if (string.IsNullOrEmpty(subject))
            throw new SecurityTokenException("The sign-in provider didn't say which account this is.");
        var email = Claim("email") ?? (provider == SignInProviders.Microsoft ? Claim("preferred_username") : null);
        return CreatePrincipal(new ExternalAccount(provider, subject, tenant, email, Claim("name") ?? reportedName));
    }

    /// <summary>The name in Apple's one-time "user" field: {"name":{"firstName":"…","lastName":"…"},…}.</summary>
    public static string? AppleName(string? userJson)
    {
        if (string.IsNullOrWhiteSpace(userJson))
            return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(userJson);
            if (!doc.RootElement.TryGetProperty("name", out var name) || name.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;
            string? Part(string p) => name.TryGetProperty(p, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var full = string.Join(" ", new[] { Part("firstName"), Part("lastName") }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return full.Length == 0 ? null : full;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static ClaimsPrincipal CreatePrincipal(ExternalAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var claims = new List<Claim>
        {
            new(ProviderClaim, account.Provider),
            new(SubjectClaim, account.Subject),
        };
        if (!string.IsNullOrEmpty(account.TenantId))
            claims.Add(new Claim(TenantClaim, account.TenantId));
        if (!string.IsNullOrEmpty(account.Email))
            claims.Add(new Claim(EmailClaim, account.Email));
        if (!string.IsNullOrEmpty(account.Name))
            claims.Add(new Claim(NameClaim, account.Name));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
    }

    /// <summary>The account in the external cookie, or null when there's none (or it isn't valid).</summary>
    public static async Task<ExternalAccount?> GetAccountAsync(HttpContext http, McmEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(environment);
        var result = await http.AuthenticateAsync(Scheme);
        if (!result.Succeeded || result.Principal is null)
            return null;
        var p = result.Principal;
        var provider = p.FindFirst(ProviderClaim)?.Value;
        var subject = p.FindFirst(SubjectClaim)?.Value;
        if (provider is null || subject is null || !SignInProviders.All.Contains(provider))
            return null;
        // The development stand-in only ever counts where the development sign-in is allowed.
        if (provider == SignInProviders.Development && !environment.DevSignInEnabled)
            return null;
        return new ExternalAccount(provider, subject, p.FindFirst(TenantClaim)?.Value,
            p.FindFirst(EmailClaim)?.Value, p.FindFirst(NameClaim)?.Value);
    }

    /// <summary>The providers turned on in this deployment, for the sign-in page's buttons.</summary>
    public static async Task<IReadOnlyList<(string Scheme, string DisplayName)>> ConfiguredProvidersAsync(IAuthenticationSchemeProvider schemes)
    {
        ArgumentNullException.ThrowIfNull(schemes);
        var all = await schemes.GetAllSchemesAsync();
        return [.. new[] { SignInProviders.Microsoft, SignInProviders.Google, SignInProviders.Apple }
            .Select(name => all.FirstOrDefault(s => s.Name == name))
            .Where(s => s is not null)
            .Select(s => (s!.Name, s.DisplayName ?? s.Name))];
    }

    /// <summary>
    /// Signs a user in to the app's own cookie and records it, with how the second factor was
    /// given (AUD-10, SEC-1). Call only after the second factor, or for an account that skips it.
    /// </summary>
    public static async Task SignInUserAsync(HttpContext http, NpgsqlDataSource dataSource, UserAccessData user, string provider, Guid loginId, string secondFactor)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(user);
        var sessionId = Guid.CreateVersion7().ToString("N");
        var identity = new ClaimsIdentity(
            [
                new Claim(McmClaimTypes.UserId, user.Id.ToString()),
                new Claim(McmClaimTypes.SessionId, sessionId),
                new Claim(McmClaimTypes.LoginId, loginId.ToString()),
                new Claim(ClaimTypes.Name, user.DisplayName),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        await http.SignOutAsync(Scheme);

        var dal = PostgresDal.ForUser(dataSource, user.Id, sessionId);
        await dal.Users.RecordSignInAsync(user.Id, http.RequestAborted);
        await dal.Audit.WriteAccessAsync(new AccessLogEntry(
            AccessAction.SignIn,
            Detail: $"{SignInProviders.DisplayName(provider)}; {secondFactor}; {DeviceDescription.From(http.Request.Headers.UserAgent)}"),
            http.RequestAborted);
    }

    public static void MapExternalSignInEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Starts a provider's sign-in. Only providers turned on in this deployment.
        app.MapGet("/sign-in/{provider}", async (string provider, IAuthenticationSchemeProvider schemes) =>
            {
                if (provider is not (SignInProviders.Microsoft or SignInProviders.Google or SignInProviders.Apple)
                    || await schemes.GetSchemeAsync(provider) is null)
                    return Results.NotFound();
                return Results.Challenge(new AuthenticationProperties { RedirectUri = "/sign-in/complete" }, [provider]);
            })
            .AllowAnonymous();

        // After the provider: a known account of an active user is signed in; an unknown account
        // goes to the request-for-access page and sees nothing else (ADM-5).
        app.MapGet("/sign-in/complete", async (HttpContext http, McmEnvironment environment, NpgsqlDataSource dataSource, SecondFactorOptions secondFactor) =>
            {
                var account = await GetAccountAsync(http, environment);
                if (account is null)
                    return Results.LocalRedirect("/sign-in");

                var system = PostgresDal.ForSystem(dataSource);
                var match = await system.Access.FindLoginAsync(account, http.RequestAborted);
                if (match is not null)
                {
                    var user = await system.Users.GetAccessAsync(match.UserId, http.RequestAborted);
                    if (user is { IsActive: true })
                    {
                        // SEC-1: the app's own second factor first, except for MCM's Microsoft 365 accounts.
                        var factors = PostgresDal.ForUser(dataSource, user.Id, null).SecondFactor;
                        if (await SecondFactor.IsRequiredAsync(account, secondFactor, factors, http.RequestAborted))
                            return Results.LocalRedirect(SecondFactor.PagePath);
                        // Signed in without a second factor: its setup closes, so a sign-in with another
                        // of the user's accounts can't set one up later (only after the Administrator's reset).
                        await factors.CloseSetupAsync(user.Id, http.RequestAborted);
                        await SignInUserAsync(http, dataSource, user, account.Provider, match.LoginId, "MCM Microsoft 365");
                        return Results.LocalRedirect("/");
                    }
                    await system.Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignInRefused, UserId: match.UserId,
                        Detail: $"user disabled; {SignInProviders.DisplayName(account.Provider)}; {DeviceDescription.From(http.Request.Headers.UserAgent)}"),
                        http.RequestAborted);
                    await http.SignOutAsync(Scheme);
                    return Results.LocalRedirect("/sign-in?failed=1");
                }

                await system.Audit.WriteAccessAsync(new AccessLogEntry(AccessAction.SignInRefused,
                    Detail: $"account without access; {SignInProviders.DisplayName(account.Provider)}; {DeviceDescription.From(http.Request.Headers.UserAgent)}"),
                    http.RequestAborted);
                return Results.LocalRedirect("/request-access");
            })
            .AllowAnonymous();

        // "Use another account": forgets the provider account in this browser.
        app.MapPost("/sign-in/forget-account", async (HttpContext http, IAntiforgery antiforgery) =>
            {
                if (!await antiforgery.IsRequestValidAsync(http))
                    return Results.BadRequest();
                await http.SignOutAsync(Scheme);
                return Results.LocalRedirect("/sign-in");
            })
            .AllowAnonymous();

        // Development only: a stand-in for a provider account the app doesn't know yet, to try
        // the request-for-access flow with synthetic data.
        app.MapPost("/dev/external-sign-in", async (
                HttpContext http,
                [FromForm] string subject,
                [FromForm] string? name,
                [FromForm] string? email,
                McmEnvironment environment) =>
            {
                if (!environment.DevSignInEnabled || string.IsNullOrWhiteSpace(subject))
                    return Results.NotFound();
                var account = new ExternalAccount(SignInProviders.Development, subject.Trim(), null,
                    string.IsNullOrWhiteSpace(email) ? null : email.Trim(), string.IsNullOrWhiteSpace(name) ? null : name.Trim());
                await http.SignInAsync(Scheme, CreatePrincipal(account));
                return Results.LocalRedirect("/sign-in/complete");
            })
            .AllowAnonymous();
    }

    /// <summary>Accepts tokens from any Microsoft tenant, as long as the issuer names the token's own tenant.</summary>
    private static string MicrosoftIssuer(string issuer, SecurityToken token, TokenValidationParameters parameters)
    {
        var tenant = token switch
        {
            JwtSecurityToken jwt => jwt.Claims.FirstOrDefault(c => c.Type == "tid")?.Value,
            Microsoft.IdentityModel.JsonWebTokens.JsonWebToken json => json.TryGetPayloadValue<string>("tid", out var tid) ? tid : null,
            _ => null,
        };
        if (tenant is not null && issuer == $"https://login.microsoftonline.com/{tenant}/v2.0")
            return issuer;
        throw new SecurityTokenInvalidIssuerException("The token's issuer isn't a Microsoft tenant.");
    }

    /// <summary>
    /// Apple's client secret: a token signed (ES256) with MCM's Sign in with Apple key, valid for
    /// five minutes. Settings: Authentication:Apple:TeamId, KeyId and PrivateKey (the .p8 file's
    /// PEM text).
    /// </summary>
    private static string AppleClientSecret(IConfigurationSection apple)
    {
        using var key = ECDsa.Create();
        // An environment variable may carry the PEM text on one line with \n for the line breaks.
        key.ImportFromPem(apple["PrivateKey"]!.Replace("\\n", "\n", StringComparison.Ordinal));
        var now = DateTime.UtcNow;
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = apple["TeamId"],
            Audience = "https://appleid.apple.com",
            Subject = new ClaimsIdentity([new Claim("sub", apple["ClientId"]!)]),
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new ECDsaSecurityKey(key)
                {
                    KeyId = apple["KeyId"],
                    // The key is disposed after this call: a cached signature provider would hold it.
                    CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false },
                },
                SecurityAlgorithms.EcdsaSha256),
        });
    }
}
