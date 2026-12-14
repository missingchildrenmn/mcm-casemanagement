using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Mcm.CaseManager.Mail;

/// <summary>
/// Sends a plain-text email. Every message the app sends is content-free (TASK-3): it says only
/// that something is waiting and links to the app; no names, case details or titles.
/// </summary>
public interface IMailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken ct = default);
}

/// <summary>
/// Configuration section "Mail" (environment variables Mail__Host and so on). With neither a host
/// nor a pickup directory, mail is off and no reminder is sent.
/// </summary>
public sealed class MailOptions
{
    public const string Section = "Mail";

    /// <summary>The SMTP server, such as MCM's Microsoft 365 (smtp.office365.com).</summary>
    public string? Host { get; set; }
    public int Port { get; set; } = 587;

    /// <summary>StartTls (default), SslOnConnect (port 465 uses it anyway), or None (only for a local test server).</summary>
    public string Security { get; set; } = "StartTls";

    /// <summary>The mailbox that signs in to send; also the OAuth user for Microsoft 365.</summary>
    public string? UserName { get; set; }

    /// <summary>A password, for a server that still takes one. Microsoft 365 is retiring this (use OAuth below).</summary>
    public string? Password { get; set; }

    /// <summary>
    /// Microsoft 365 with OAuth (client credentials): the Entra tenant and an app registration
    /// allowed to send as <see cref="UserName"/> (SMTP.SendAsApp). With these set, no password is used.
    /// </summary>
    public string? OAuthTenantId { get; set; }
    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecret { get; set; }

    public bool UsesOAuth => !string.IsNullOrWhiteSpace(OAuthClientId);

    /// <summary>The sender address.</summary>
    public string? From { get; set; }
    public string FromName { get; set; } = "MCM Case Manager";

    /// <summary>Development: write each message as an .eml file here instead of sending it.</summary>
    public string? PickupDirectory { get; set; }

    /// <summary>The app's address, for the link in each message, such as https://cases.example.org/.</summary>
    public string? AppUrl { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(PickupDirectory)
        || (!string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From));
}

/// <summary>Sends through the configured SMTP server, or writes to the pickup directory.</summary>
public sealed class MailSender(MailOptions options, IHttpClientFactory httpClients) : IMailSender
{
    private readonly SemaphoreSlim tokenLock = new(1, 1);
    private string? token;
    private DateTimeOffset tokenExpires;

    public async Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(options.FromName, options.From ?? "reminders@localhost"));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };

        if (!string.IsNullOrWhiteSpace(options.PickupDirectory))
        {
            Directory.CreateDirectory(options.PickupDirectory);
            var path = Path.Combine(options.PickupDirectory, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.eml");
            await message.WriteToAsync(path, ct);
            return;
        }

        using var client = new SmtpClient();
        // Port 465 speaks TLS from the start, unless Security says otherwise (None for a local test server).
        var security = options.Security.Trim().ToUpperInvariant() switch
        {
            "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
            "NONE" => SecureSocketOptions.None,
            _ => options.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
        };
        await client.ConnectAsync(options.Host ?? throw new InvalidOperationException("Mail:Host is not set."), options.Port, security, ct);
        if (options.UsesOAuth)
        {
            var user = options.UserName ?? options.From ?? throw new InvalidOperationException("Mail:UserName is not set.");
            try
            {
                await client.AuthenticateAsync(new SaslMechanismOAuth2(user, await TokenAsync(ct)), ct);
            }
            catch (MailKit.Security.AuthenticationException)
            {
                // A secret rotated or consent changed: drop the kept token and try once with a new one.
                ForgetToken();
                await client.AuthenticateAsync(new SaslMechanismOAuth2(user, await TokenAsync(ct)), ct);
            }
        }
        else if (!string.IsNullOrEmpty(options.UserName))
            await client.AuthenticateAsync(options.UserName, options.Password ?? string.Empty, ct);
        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
    }

    private void ForgetToken() => token = null;

    /// <summary>An access token for Exchange Online's SMTP, from Microsoft's sign-in service, kept until shortly before it expires.</summary>
    private async Task<string> TokenAsync(CancellationToken ct)
    {
        await tokenLock.WaitAsync(ct);
        try
        {
            if (token is not null && DateTimeOffset.UtcNow < tokenExpires)
                return token;
            using var http = httpClients.CreateClient(nameof(MailSender));
            using var response = await http.PostAsync(
                new Uri($"https://login.microsoftonline.com/{Uri.EscapeDataString(options.OAuthTenantId ?? throw new InvalidOperationException("Mail:OAuthTenantId is not set."))}/oauth2/v2.0/token"),
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = options.OAuthClientId ?? string.Empty,
                    ["client_secret"] = options.OAuthClientSecret ?? string.Empty,
                    ["scope"] = "https://outlook.office365.com/.default",
                }), ct);
            response.EnsureSuccessStatusCode();
            using var json = await System.Text.Json.JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            token = json.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("No access token in the response.");
            var seconds = json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
            tokenExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, seconds - 300));
            return token;
        }
        finally
        {
            tokenLock.Release();
        }
    }
}

/// <summary>
/// The only texts the app ever emails (TASK-3): what kind of thing is waiting, and a link. Never
/// a name, case number, task title or anything from a record.
/// </summary>
public static class MailTexts
{
    public const string AlertsSubject = "MCM Case Manager: you have new alerts";
    public const string DailySubject = "MCM Case Manager: something needs your attention";
    public const string HoursSubject = "MCM Case Manager: log your volunteer hours";

    public static string Alerts(string? appUrl)
        => Body("You have new alerts in MCM Case Manager.", "They are on your \"My work\" page.", appUrl);

    /// <param name="tasksDue">Tasks due today or overdue.</param>
    /// <param name="renewals">Certifications or screenings to renew.</param>
    public static string Daily(bool tasksDue, bool renewals, string? appUrl)
    {
        var what = (tasksDue, renewals) switch
        {
            (true, true) => "You have tasks due or overdue, and certifications or screenings to renew, in MCM Case Manager.",
            (true, false) => "You have tasks due or overdue in MCM Case Manager.",
            _ => "You have certifications or screenings to renew in MCM Case Manager.",
        };
        return Body(what, "They are on your \"My work\" page.", appUrl);
    }

    public static string Hours(string? appUrl)
        => Body("A reminder to log your volunteer hours for last month in MCM Case Manager, if you haven't yet.",
            "Use \"Log time\" on your \"My work\" page.", appUrl);

    private static string Body(string what, string where, string? appUrl)
        => $"""
            {what}
            {where}

            Sign in at {(string.IsNullOrWhiteSpace(appUrl) ? "the MCM Case Manager address you usually use" : appUrl)}

            This email leaves out all details on purpose. Please don't reply to it.
            """;
}
