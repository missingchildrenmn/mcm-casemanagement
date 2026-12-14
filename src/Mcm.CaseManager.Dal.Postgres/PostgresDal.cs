using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// Data-layer objects for a fixed user, outside the request's DI scope: used by sign-in and by
/// the background session check, where there's no signed-in principal to read yet.
/// </summary>
/// <remarks>The access log is written on a separate connection from <paramref name="auditDataSource"/> (the same pool when not given).</remarks>
public sealed class PostgresDal(NpgsqlDataSource dataSource, IUserContext userContext, NpgsqlDataSource? auditDataSource = null)
{
    private readonly DbSessionFactory _sessions = new(dataSource, userContext);

    public IUserDal Users => new UserDal(_sessions);

    public IAccessDal Access => new AccessDal(_sessions);

    public ISecondFactorDal SecondFactor => new SecondFactorDal(_sessions);

    public IAuditDal Audit => new AuditDal(_sessions, userContext, auditDataSource ?? dataSource);

    public static PostgresDal ForSystem(NpgsqlDataSource dataSource) => new(dataSource, FixedUserContext.System);

    public static PostgresDal ForUser(NpgsqlDataSource dataSource, Guid userId, string? sessionId)
        => new(dataSource, new FixedUserContext(userId, sessionId));
}
