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

    /// <summary>StartTls (default), SslOnConnect, or None (only for a local test server).</summary>
    public string Security { get; set; } = "StartTls";
    public string? UserName { get; set; }
    public string? Password { get; set; }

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
public sealed class MailSender(MailOptions options) : IMailSender
{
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
        var security = options.Security.Trim().ToUpperInvariant() switch
        {
            "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
            "NONE" => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };
        await client.ConnectAsync(options.Host ?? throw new InvalidOperationException("Mail:Host is not set."), options.Port, security, ct);
        if (!string.IsNullOrEmpty(options.UserName))
            await client.AuthenticateAsync(options.UserName, options.Password ?? string.Empty, ct);
        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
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
