using Dapper;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Dal.Postgres;

public sealed class UserDal(DbSessionFactory sessions) : IUserDal
{
    private const string AccessSql = """
        SELECT u.id AS "Id",
               u.display_name AS "DisplayName",
               u.status = 'active' AS "IsActive",
               coalesce(array_agg(r.role ORDER BY r.role) FILTER (WHERE r.role IS NOT NULL), '{}') AS "Roles"
          FROM mcm.app_user u
          LEFT JOIN mcm.app_user_role r ON r.user_id = u.id
        """;

    public async Task<UserAccessData?> GetAccessAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<UserRow>(
            s.Command(AccessSql + " WHERE u.id = @userId GROUP BY u.id", new { userId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task<UserAccessData?> GetAccessAsync(Guid userId, Guid? loginId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var row = await s.Connection.QuerySingleOrDefaultAsync<UserRow>(s.Command(AccessSql + """
             WHERE u.id = @userId
               AND (@loginId::uuid IS NULL OR EXISTS (SELECT 1 FROM mcm.user_login l WHERE l.id = @loginId AND l.user_id = u.id))
             GROUP BY u.id
            """, new { userId, loginId }, ct));
        await s.CommitAsync(ct);
        return row?.ToData();
    }

    public async Task RecordSignInAsync(Guid userId, CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        await s.Connection.ExecuteAsync(s.Command(
            "UPDATE mcm.app_user SET last_sign_in = now() WHERE id = @userId", new { userId }, ct));
        await s.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<UserAccessData>> ListActiveAsync(CancellationToken ct = default)
    {
        await using var s = await sessions.BeginAsync(ct);
        var rows = await s.Connection.QueryAsync<UserRow>(s.Command(
            AccessSql + " WHERE u.status = 'active' GROUP BY u.id ORDER BY u.display_name", ct: ct));
        await s.CommitAsync(ct);
        return [.. rows.Select(r => r.ToData())];
    }

    private sealed class UserRow
    {
        public Guid Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public string[] Roles { get; set; } = [];

        public UserAccessData ToData() => new(Id, DisplayName, IsActive, Roles);
    }
}
