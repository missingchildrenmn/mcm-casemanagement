using System.Security.Cryptography;
using System.Text;
using Bogus;
using Dapper;
using Npgsql;

namespace Mcm.CaseManager.SyntheticData;

/// <summary>
/// Fake tasks and files for trying "my work", the task screens and the file viewer (TASK-1,
/// TASK-2, DOC-1, DOC-2). Files are small generated text notes and emails; nothing comes from
/// real people.
/// </summary>
internal static class SyntheticTasksAndFiles
{
    private static readonly string[] Titles =
    [
        "Call the family back", "Ask the police for the report number", "Send the intake checklist",
        "Check social media for new posts", "Follow up with the school counselor", "Update the flyer",
        "Confirm the interpreter for Thursday", "Review the new tip",
    ];

    public static async Task<(int Tasks, int Files)> AddAsync(NpgsqlConnection connection, NpgsqlTransaction tx, int seed, CancellationToken ct)
    {
        var f = new Faker("en_US") { Random = new Randomizer(seed) };
        var users = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT DISTINCT user_id FROM mcm.app_user_role WHERE role IN ('intake', 'case_worker', 'director') ORDER BY user_id",
            transaction: tx, cancellationToken: ct))).ToList();
        var inquiries = (await connection.QueryAsync<Guid>(new CommandDefinition(
            "SELECT id FROM mcm.inquiry ORDER BY received_at DESC LIMIT 15", transaction: tx, cancellationToken: ct))).ToList();
        if (users.Count == 0 || inquiries.Count == 0)
            return (0, 0);

        var today = DateTime.UtcNow.Date;
        var tasks = 0;
        foreach (var user in users)
        {
            for (var i = 0; i < 4; i++)
            {
                var done = f.Random.Bool(0.2f);
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO mcm.task (title, owner_user_id, due_on, priority, status, inquiry_id, created_by_user,
                                          completed_at, completed_by)
                    VALUES (@title, @user, @due::date, @priority, @status, @inquiry, @user,
                            CASE WHEN @done THEN now() END, CASE WHEN @done THEN @user END)
                    """,
                    new
                    {
                        title = f.Random.ArrayElement(Titles),
                        user,
                        due = f.Random.Bool(0.8f) ? today.AddDays(f.Random.Int(-5, 14)) : (DateTime?)null,
                        priority = f.Random.ArrayElement(new[] { "high", "normal", "normal", "low" }),
                        status = done ? "done" : "open",
                        inquiry = f.Random.Bool(0.7f) ? f.Random.ListItem(inquiries) : (Guid?)null,
                        done,
                    }, tx, cancellationToken: ct));
                tasks++;
            }
        }

        var files = 0;
        foreach (var inquiry in inquiries.Take(6))
        {
            var (name, type, bytes) = files % 2 == 0
                ? ("call-notes.txt", "text/plain",
                    Encoding.UTF8.GetBytes($"Synthetic call notes\r\n\r\n{f.Lorem.Paragraphs(2)}\r\n"))
                : ("forwarded-message.eml", "message/rfc822", Encoding.UTF8.GetBytes(Email(f)));
            var id = await connection.ExecuteScalarAsync<Guid>(new CommandDefinition(
                """
                INSERT INTO mcm.document (file_name, content_type, size_bytes, sha256, description, source, classification, uploaded_by)
                VALUES (@name, @type, @size, @sha, @description, 'Synthetic data', 'standard', @user)
                RETURNING id
                """,
                new { name, type, size = bytes.LongLength, sha = SHA256.HashData(bytes), description = "Synthetic file for trying the viewer", user = users[0] },
                tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO mcm.document_chunk (document_id, seq, data) VALUES (@id, 0, @bytes)",
                new { id, bytes }, tx, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO mcm.document_link (document_id, inquiry_id, linked_by) VALUES (@id, @inquiry, @user)",
                new { id, inquiry, user = users[0] }, tx, cancellationToken: ct));
            files++;
        }
        return (tasks, files);
    }

    private static string Email(Faker f) => string.Join("\r\n",
        $"From: {f.Name.FullName()} <{f.Internet.UserName().ToLowerInvariant()}@example.org>",
        "To: Intake <intake@example.org>",
        "Subject: Information about the flyer",
        "Date: Tue, 8 Dec 2026 10:00:00 -0600",
        "MIME-Version: 1.0",
        "Content-Type: text/plain; charset=utf-8",
        "",
        "Hello,",
        "",
        "I think I saw the young person from your flyer near the library last weekend. (Synthetic test email.)",
        "",
        "Thanks");
}
