using Dapper;

namespace Mcm.CaseManager.Tests;

/// <summary>Creates synthetic users and cases for a test, through the application's login.</summary>
public static class TestData
{
    private static int caseCounter;

    public static async Task<Guid> CreateUserAsync(params string[] roles)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            "INSERT INTO mcm.app_user (display_name) VALUES (@name) RETURNING id",
            new { name = "Test user " + Guid.NewGuid().ToString("N")[..8] }));
        foreach (var role in roles)
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.app_user_role (user_id, role) VALUES (@id, @role)", new { id, role }));
        await s.CommitAsync();
        return id;
    }

    public static async Task<Guid> CreateCaseAsync(string status = "open")
    {
        var n = Interlocked.Increment(ref caseCounter);
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            """
            INSERT INTO mcm.case_file (number, status, opened_at, closed_at)
            VALUES (@number, @status, now() - interval '10 days', CASE WHEN @status = 'closed' THEN now() END)
            RETURNING id
            """,
            new { number = $"T-{Guid.NewGuid():N}"[..14] + n, status }));
        await s.CommitAsync();
        return id;
    }

    public static async Task AssignAsync(Guid caseId, Guid userId, string access = "edit", bool lead = false, bool ended = false)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            """
            INSERT INTO mcm.case_assignment (case_id, user_id, access, is_lead, ended_at)
            VALUES (@caseId, @userId, @access, @lead, CASE WHEN @ended THEN now() END)
            """,
            new { caseId, userId, access, lead, ended }));
        await s.CommitAsync();
    }

    public static async Task DisableAsync(Guid userId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.app_user SET status = 'disabled' WHERE id = @userId", new { userId }));
        await s.CommitAsync();
    }
}
