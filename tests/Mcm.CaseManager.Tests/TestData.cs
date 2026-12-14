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
            WITH category AS (SELECT id FROM mcm.case_category ORDER BY sort_order, name LIMIT 1)
            INSERT INTO mcm.case_file (number, status, opened_at, closed_at, opening_category_id, current_category_id, closing_category_id)
            SELECT @number, @status, now() - interval '10 days', CASE WHEN @status = 'closed' THEN now() END,
                   category.id, category.id, CASE WHEN @status = 'closed' THEN category.id END
              FROM category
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

    /// <summary>A synthetic person, written directly (no access log), with optional rows.</summary>
    public static async Task<Guid> CreatePersonAsync(string given, string family, DateTime? birthDate = null,
        int? birthYear = null, string[]? aliases = null, string[]? phones = null, string[]? emails = null)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
            """
            INSERT INTO mcm.person (given_name, family_name, birth_date, birth_year)
            VALUES (@given, @family, @birthDate::date, @birthYear) RETURNING id
            """,
            new { given, family, birthDate = birthDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), birthYear }));
        foreach (var alias in aliases ?? [])
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.person_alias (person_id, name) VALUES (@id, @alias)", new { id, alias }));
        foreach (var phone in phones ?? [])
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@id, 'phone', @phone)", new { id, phone }));
        foreach (var email in emails ?? [])
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.contact_method (person_id, kind, value) VALUES (@id, 'email', @email)", new { id, email }));
        await s.CommitAsync();
        return id;
    }

    public static async Task DisableAsync(Guid userId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.app_user SET status = 'disabled' WHERE id = @userId", new { userId }));
        await s.CommitAsync();
    }
}
