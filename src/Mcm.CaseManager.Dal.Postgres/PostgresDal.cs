using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Data-layer objects for a fixed user, outside the request's DI scope: used by sign-in and by
/// the background session check, where there's no signed-in principal to read yet.
/// </summary>
public sealed class PostgresDal(NpgsqlDataSource dataSource, IUserContext userContext)
{
    private readonly DbSessionFactory _sessions = new(dataSource, userContext);

    public IUserDal Users => new UserDal(_sessions);

    public IAuditDal Audit => new AuditDal(_sessions, userContext);

    public static PostgresDal ForSystem(NpgsqlDataSource dataSource) => new(dataSource, FixedUserContext.System);

    public static PostgresDal ForUser(NpgsqlDataSource dataSource, Guid userId, string? sessionId)
        => new(dataSource, new FixedUserContext(userId, sessionId));
}
