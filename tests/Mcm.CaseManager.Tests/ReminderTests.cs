using System.Collections.Concurrent;
using Dapper;
using Mcm.CaseManager.Business.Tasks;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Mail;
using Microsoft.Extensions.Logging.Abstractions;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Content-free reminder emails (TASK-3, HOME-4, VOL-7).</summary>
[TestClass]
public sealed class ReminderTests
{
    private sealed class CapturingMail : IMailSender
    {
        public ConcurrentBag<(string To, string Subject, string Body)> Sent { get; } = [];

        public Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
        {
            Sent.Add((to, subject, body));
            return Task.CompletedTask;
        }
    }

    private static Task<int?> RunAsync(CapturingMail mail, DateTimeOffset now, Guid user)
        => Mailer(mail).RunOnceAsync(now, CancellationToken.None, new HashSet<Guid> { user });

    private static ReminderMailer Mailer(CapturingMail mail)
        => new(TestDatabase.AppDataSource, mail, new MailOptions { PickupDirectory = "unused", AppUrl = "https://cases.example.org/" },
            TimeProvider.System, NullLogger<ReminderMailer>.Instance);

    /// <summary>A Minnesota time today (or <paramref name="day"/>).</summary>
    private static DateTimeOffset LocalAt(int hour, int minute = 0, DateOnly? day = null)
    {
        var local = (day ?? McmTime.LocalDate(DateTimeOffset.UtcNow)).ToDateTime(new TimeOnly(hour, minute));
        return new DateTimeOffset(local, McmTime.Zone.GetUtcOffset(local));
    }

    private static async Task<(Guid User, string Email)> UserWithEmailAsync(string role)
    {
        var user = await TestData.CreateUserAsync(role);
        var email = $"u{Guid.NewGuid():N}@example.org";
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET notice_email = @email WHERE id = @user", new { email, user }));
        await s.CommitAsync();
        return (user, email);
    }

    private static async Task SetAsync(string name, string value)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.setting SET value = @value WHERE name = @name", new { name, value }));
        await s.CommitAsync();
    }

    [TestMethod]
    public async Task TasksDueAreRemindedOnceADayWithNoDetails()
    {
        var (worker, email) = await UserWithEmailAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(worker)))
        {
            var t = await host.GetDataPortal<TaskEdit>().PortalCreateAsync();
            t.Title = "Synthetic: call Robin Hourly about the binder";
            t.DueOn = McmTime.LocalDate(DateTimeOffset.UtcNow).AddDays(-1).ToDateTime(TimeOnly.MinValue);
            _ = await t.SaveAsync();
        }

        var mail = new CapturingMail();
        // Before 7 AM nothing goes out.
        _ = await RunAsync(mail, LocalAt(6, 30), worker);
        Assert.IsFalse(mail.Sent.Any(m => m.To == email));

        _ = await RunAsync(mail, LocalAt(8), worker);
        var sent = mail.Sent.Where(m => m.To == email).ToList();
        Assert.AreEqual(1, sent.Count);
        Assert.AreEqual(MailTexts.DailySubject, sent[0].Subject);
        StringAssert.Contains(sent[0].Body, "tasks due or overdue");
        StringAssert.Contains(sent[0].Body, "https://cases.example.org/");
        Assert.IsFalse(sent[0].Body.Contains("Robin", StringComparison.Ordinal) || sent[0].Body.Contains("binder", StringComparison.Ordinal),
            "TASK-3: no titles, names or details.");

        // Once a day.
        _ = await RunAsync(mail, LocalAt(9), worker);
        Assert.AreEqual(1, mail.Sent.Count(m => m.To == email));
    }

    [TestMethod]
    public async Task NewAlertsAreEmailedAtMostHourly()
    {
        var (director, email) = await UserWithEmailAsync("director");
        async Task<Guid> RaiseAsync()
        {
            await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
            var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.alert (user_id, kind) VALUES (@director, 'possible_match') RETURNING id", new { director }));
            await s.CommitAsync();
            return id;
        }
        var first = await RaiseAsync();
        var mail = new CapturingMail();
        // A daytime check: alerts wait for 7 AM to 9 PM.
        _ = await RunAsync(mail, LocalAt(10), director);
        var sent = mail.Sent.Where(m => m.To == email).ToList();
        Assert.AreEqual(1, sent.Count);
        Assert.AreEqual(MailTexts.AlertsSubject, sent[0].Subject);

        var second = await RaiseAsync();
        _ = await RunAsync(mail, LocalAt(10, 30), director);
        Assert.AreEqual(1, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.AlertsSubject), "Spaced an hour apart.");
        _ = await RunAsync(mail, LocalAt(11, 1), director);
        Assert.AreEqual(2, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.AlertsSubject));
        _ = await RaiseAsync();
        _ = await RunAsync(mail, LocalAt(22), director);
        Assert.AreEqual(2, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.AlertsSubject), "Not after 9 PM.");

        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(2, await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM mcm.alert WHERE id = ANY(@ids) AND emailed_at IS NOT NULL", new { ids = new[] { first, second } }));
    }

    [TestMethod]
    public async Task TheMonthlyHoursReminderIsOptional()
    {
        var (user, email) = await UserWithEmailAsync("case_worker");
        var person = await TestData.CreatePersonAsync("Robin", "Monthly" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @person WHERE id = @user", new { person, user }));
            await s.CommitAsync();
        }
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        var firstOfNextMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(1);

        var mail = new CapturingMail();
        _ = await RunAsync(mail, LocalAt(8, day: firstOfNextMonth), user);
        Assert.IsFalse(mail.Sent.Any(m => m.To == email && m.Subject == MailTexts.HoursSubject), "Off by default (VOL-7).");

        await SetAsync("mail_hours_reminder", "true");
        try
        {
            // Turned on mid-month: waits for the next first.
            _ = await RunAsync(mail, LocalAt(8, day: firstOfNextMonth.AddDays(ReminderMailer.HoursCatchUpDays)), user);
            Assert.IsFalse(mail.Sent.Any(m => m.To == email && m.Subject == MailTexts.HoursSubject), "Not mid-month.");
            // Missed on the first (the app was down): caught up in the first week, once.
            _ = await RunAsync(mail, LocalAt(8, day: firstOfNextMonth.AddDays(1)), user);
            Assert.AreEqual(1, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.HoursSubject));
            _ = await RunAsync(mail, LocalAt(9, day: firstOfNextMonth.AddDays(2)), user);
            Assert.AreEqual(1, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.HoursSubject), "Once a month.");
            _ = await RunAsync(mail, LocalAt(8, day: firstOfNextMonth.AddMonths(1)), user);
            Assert.AreEqual(2, mail.Sent.Count(m => m.To == email && m.Subject == MailTexts.HoursSubject), "Next month again.");
        }
        finally
        {
            await SetAsync("mail_hours_reminder", "false");
        }
    }
}
