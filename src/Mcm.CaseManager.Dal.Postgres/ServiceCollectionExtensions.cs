using Mcm.CaseManager.Dal;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PostgreSQL data layer on the application's login. The caller registers
    /// <see cref="IUserContext"/>.
    /// </summary>
    public static IServiceCollection AddMcmPostgres(this IServiceCollection services, string appConnectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(appConnectionString);
        services.AddSingleton(builder.Build());
        services.AddScoped<DbSessionFactory>();
        services.AddScoped<IDalSessionFactory>(sp => sp.GetRequiredService<DbSessionFactory>());
        services.AddScoped<IUserDal, UserDal>();
        services.AddScoped<ICaseDal, CaseDal>();
        services.AddScoped<IPersonDal, PersonDal>();
        services.AddScoped<IAuditDal, AuditDal>();
        return services;
    }
}
