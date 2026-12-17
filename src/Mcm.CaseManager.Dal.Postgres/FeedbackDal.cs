using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class FeedbackDal(DbSessionFactory sessions) : IFeedbackDal
{
    private const string Columns = """
        f.id, f.submitted_at AS SubmittedAt, f.user_name AS UserName, f.page_route AS PageRoute, f.body,
        f.status, f.issue_url AS IssueUrl, f.reply, f.replied_at AS RepliedAt
        """;

    public async Task<bool> IsOpenAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var open = DatabaseInfo.AllowsSyntheticData(await DatabaseInfo.GetEnvironmentAsync(s.Connection, ct));
        await s.CommitAsync(ct);
        return open;
    }

    public async Task<Guid> AddAsync(FeedbackNew feedback, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(feedback);
        var body = feedback.Body?.Trim() ?? string.Empty;
        if (body.Length == 0)
            throw new ChangeRefusedException("Write your feedback first.");
        if (body.Length > FeedbackLimits.Body)
            throw new ChangeRefusedException($"Feedback can be at most {FeedbackLimits.Body} characters.");
        await using var s = await sessions.BeginAsync(ct);
        if (s.UserId is null)
            throw new ChangeRefusedException("Sign in to send feedback.");
        if (!DatabaseInfo.AllowsSyntheticData(await DatabaseInfo.GetEnvironmentAsync(s.Connection, ct)))
            throw new ChangeRefusedException("Feedback is only collected while the app is being tested.");
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
            INSERT INTO mcm.feedback (user_id, user_name, page_route, page_component, app_version, body)
            SELECT u.id, u.display_name, @route, @component, @version, @body
              FROM mcm.app_user u
             WHERE u.id = @userId AND u.status = 'active'
            RETURNING id
            """, new
        {
            userId = s.UserId,
            route = Clip(feedback.PageRoute),
            component = Clip(feedback.PageComponent),
            version = Clip(feedback.AppVersion),
            body,
        }, ct));
        if (id == Guid.Empty)
            throw new ChangeRefusedException("Your account can't send feedback.");
        await s.CommitAsync(ct);
        return id;
    }

    public async Task<IReadOnlyList<FeedbackData>> ListOwnAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = (await s.Connection.QueryAsync<FeedbackData>(s.Command(
            $"SELECT {Columns} FROM mcm.feedback f WHERE f.user_id = @userId ORDER BY f.submitted_at DESC",
            new { userId = s.UserId }, ct))).ToList();
        await s.CommitAsync(ct);
        return rows;
    }

    public async Task<IReadOnlyList<FeedbackData>> ListAllAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        if (!await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT mcm.user_has_role(@userId, 'administrator')", new { userId = s.UserId }, ct)))
            throw new ChangeRefusedException("Only the Administrator can see everyone's feedback.");
        var rows = (await s.Connection.QueryAsync<FeedbackData>(s.Command(
            $"SELECT {Columns} FROM mcm.feedback f ORDER BY f.submitted_at DESC", null, ct))).ToList();
        await s.CommitAsync(ct);
        return rows;
    }

    private static string? Clip(string? value)
    {
        value = value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length > FeedbackLimits.Page ? value[..FeedbackLimits.Page] : value;
    }
}
