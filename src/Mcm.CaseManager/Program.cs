using Csla.Configuration;
using Mcm.CaseManager;
using Mcm.CaseManager.Business.Security;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Components;
using Mcm.CaseManager.Documents;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Mcm.CaseManager.Security;
using Mcm.CaseManager.Telemetry;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// One-off command for a new deployment: prints the code for its first Administrator
// (deploy/runbooks: "First Administrator"), then exits.
//   dotnet Mcm.CaseManager.dll first-administrator-code "Their name"
if (args is ["first-administrator-code", .. var nameParts])
{
    // The rest of the arguments make the name, so it works unquoted too (Azure's
    // `az containerapp exec` splits the command on spaces: no shell in the image to keep quotes).
    // Anything that looks like a setting (--Key=value, /Key) is refused, never taken into the name.
    var firstAdministratorName = string.Join(' ', nameParts).Trim();
    if (string.IsNullOrWhiteSpace(firstAdministratorName)
        || nameParts.Any(p => p.StartsWith('-') || p.StartsWith('/') || p.Contains('=')))
    {
        await Console.Error.WriteLineAsync("Usage: dotnet Mcm.CaseManager.dll first-administrator-code \"Their name\"");
        return 2;
    }
    return await FirstAdministrator.PrintCodeAsync(builder.Configuration, firstAdministratorName);
}

var appConnectionString = builder.Configuration.GetConnectionString("App")
    ?? throw new InvalidOperationException("ConnectionStrings:App is not set.");
var migrationConnectionString = builder.Configuration.GetConnectionString("Migrations");

// DOC-5: uploads are checked by ClamAV's clamd when "Malware:Host" is set. Scanning is optional
// (off by default: the scanner's memory costs more than MCM may want to pay); without it uploads
// are stored and marked not scanned. Programs and scripts are refused either way.
var malwareOptions = builder.Configuration.GetSection(MalwareScanOptions.Section).Get<MalwareScanOptions>() ?? new MalwareScanOptions();
if (!string.IsNullOrWhiteSpace(malwareOptions.Host))
{
    malwareOptions.Validate();
    builder.Services.AddSingleton(malwareOptions);
    builder.Services.AddSingleton<IMalwareScanner, ClamAvScanner>();
}

// Data layer on the application's login (mcm_app).
builder.Services.AddMcmPostgres(appConnectionString);
builder.Services.AddScoped<IUserContext, CslaUserContext>();
builder.Services.AddSingleton(TimeProvider.System);
// LINK-2: the nightly cross-case match check.
builder.Services.AddHostedService<NightlyMatchCheck>();
// TASK-3, HOME-4, TEAM-15, VOL-7: content-free reminder emails ("Mail" settings; off when not set).
var mailOptions = builder.Configuration.GetSection(Mcm.CaseManager.Mail.MailOptions.Section).Get<Mcm.CaseManager.Mail.MailOptions>()
    ?? new Mcm.CaseManager.Mail.MailOptions();
builder.Services.AddSingleton(mailOptions);
builder.Services.AddHttpClient(nameof(Mcm.CaseManager.Mail.MailSender));
builder.Services.AddSingleton<Mcm.CaseManager.Mail.IMailSender, Mcm.CaseManager.Mail.MailSender>();
builder.Services.AddHostedService<Mcm.CaseManager.Mail.ReminderMailer>();
builder.Services.AddSingleton<DocumentUploads>();
builder.Services.AddScoped<DocumentFiles>();

// Data-protection keys live in PostgreSQL, so the container keeps no state (MNT-4).
builder.Services.AddDataProtection().SetApplicationName("mcm-casemanager");
builder.Services.AddOptions<KeyManagementOptions>()
    .Configure<NpgsqlDataSource>((options, dataSource) =>
        options.XmlRepository = new DataProtectionKeyRepository(dataSource));

// Sign-in. The cookie carries only the user id and session id; roles are read from the
// database on every request (ADM-8). Microsoft, Google and Apple accounts only identify the
// person (ADM-2): see Security/ExternalSignIn.cs.
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "mcm.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // HTTPS-only cookies, except in local development over plain HTTP (Docker Compose).
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.LoginPath = "/sign-in";
        options.LogoutPath = "/sign-out";
        options.AccessDeniedPath = "/access-denied";
        // Ends after inactivity (SEC-5): open pages renew it while there's activity (js/session.js).
        options.ExpireTimeSpan = McmSession.IdleTimeout;
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = McmCookieEvents.ValidatePrincipalAsync;
    })
    .AddMcmExternalSignIn(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, McmRevalidatingAuthenticationStateProvider>();

builder.Services.AddCsla(options => options
    .AddAspNetCore()
    .AddServerSideBlazor(blazor => blazor.UseInMemoryApplicationContextManager = true));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
    .AddCheck<MalwareScannerHealthCheck>("malware-scanner", tags: ["ready"]);

builder.Services.AddSingleton<McmEnvironment>();

// OpenTelemetry over OTLP, only to a collector run by MCM (or Rocky before go-live), and only
// when OTEL_EXPORTER_OTLP_ENDPOINT is set (plan.md section 4; SEC-8 safeguards in Telemetry/).
var telemetryOn = builder.AddMcmTelemetry();
// Console logs as JSON lines with the same rule ("Logging:Console:FormatterName"; plain text in development).
builder.Logging.AddConsoleFormatter<McmJsonConsoleFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>();
builder.Services.AddSingleton(SecondFactorOptions.From(builder.Configuration));
builder.Services.AddSingleton<PasskeyChallenges>();

var app = builder.Build();
// Before the migrations, so they are traced and timed too.
app.Services.StartMcmTelemetry();
app.Logger.LogInformation(telemetryOn ? "OpenTelemetry export is on." : "OpenTelemetry export is off (OTEL_EXPORTER_OTLP_ENDPOINT isn't set).");

// Migrations run on the migration login (mcm_owner), never on the application's login.
try
{
    if (!string.IsNullOrWhiteSpace(migrationConnectionString))
    {
        var runner = new MigrationRunner(migrationConnectionString,
            app.Services.GetRequiredService<ILogger<MigrationRunner>>());
        await runner.RunAsync();
    }
    await app.Services.GetRequiredService<McmEnvironment>().InitializeAsync();
}
catch (Exception ex)
{
    // Logged and sent before the process ends: otherwise a failed migration leaves no trace in a collector.
    // Not rethrown: the runtime would print the exception's message to the console unscrubbed (SEC-8).
    app.Logger.LogCritical(ex, "Startup failed ({Error}).", ex.GetType().Name);
    app.Services.FlushMcmTelemetry();
    // Disposing the app also empties the console logger's queue.
    await app.DisposeAsync();
    return 1;
}
if (string.IsNullOrWhiteSpace(malwareOptions.Host) && !app.Environment.IsDevelopment())
    app.Logger.LogWarning("Malware scanning is off (Malware:Host isn't set): uploads are stored as not scanned (DOC-5).");

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseMcmTelemetry();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseMiddleware<SecurityHeadersMiddleware>();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapHealthChecks("/healthz", new() { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/readyz", new() { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();
app.MapSignInEndpoints();
app.MapExternalSignInEndpoints();
app.MapSecondFactorEndpoints();
app.MapDocumentEndpoints();
Mcm.CaseManager.Admin.FullExportEndpoints.MapFullExportEndpoints(app);

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.RunAsync();
return 0;

/// <summary>Entry point, visible to tests.</summary>
public partial class Program;
