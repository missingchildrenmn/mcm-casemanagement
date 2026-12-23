using Mcm.CaseManager.Dal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PostgreSQL data layer on the application's login. The caller registers
    /// <see cref="IUserContext"/>.
    /// </summary>
    /// <param name="auditConnectionString">For the access log's own data source; the application's login when not given.</param>
    public static IServiceCollection AddMcmPostgres(this IServiceCollection services, string appConnectionString, string? auditConnectionString = null)
    {
        // Built by a factory so the container owns it and closes its pooled connections when
        // the provider is disposed (an instance registration is never disposed).
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(WithPoolLimit(appConnectionString, AppMaxPoolSize)).Build());
        services.AddKeyedSingleton(McmDataSources.Audit,
            (_, _) => new NpgsqlDataSourceBuilder(WithPoolLimit(auditConnectionString ?? appConnectionString, AuditMaxPoolSize)).Build());
        services.AddScoped<DbSessionFactory>();
        services.AddScoped<IDalSessionFactory>(sp => sp.GetRequiredService<DbSessionFactory>());
        services.AddScoped<IUserDal, UserDal>();
        services.AddScoped<ICaseDal, CaseDal>();
        services.AddScoped<IPersonDal, PersonDal>();
        services.AddScoped<IInquiryDal, InquiryDal>();
        services.AddScoped<IActivityDal, ActivityDal>();
        services.AddScoped<IRecentDal, RecentDal>();
        services.AddScoped<ITaskDal, TaskDal>();
        // DOC-5: the app registers ClamAvScanner when "Malware:Host" is set (before this call).
        services.TryAddSingleton<IMalwareScanner, NoMalwareScanner>();
        services.AddScoped<IDocumentStore, PostgresDocumentStore>();
        services.AddScoped<IDocumentDal, DocumentDal>();
        services.AddScoped<IAuditDal, AuditDal>();
        services.AddScoped<ILookupAdminDal, LookupAdminDal>();
        services.AddScoped<ITagDal, TagDal>();
        services.AddScoped<IAuditReportDal, AuditReportDal>();
        services.AddScoped<IAccessReviewDal, AccessReviewDal>();
        services.AddScoped<ITeamDal, TeamDal>();
        services.AddScoped<ITrainingDal, TrainingDal>();
        services.AddScoped<IScreeningDal, ScreeningDal>();
        services.AddScoped<IMemberDal, MemberDal>();
        services.AddScoped<ISettingsDal, SettingsDal>();
        services.AddScoped<IAccessDal, AccessDal>();
        services.AddScoped<IIntakeDal, IntakeDal>();
        services.AddScoped<ICaseParticipantDal, CaseParticipantDal>();
        services.AddScoped<ICaseStatusDal, CaseStatusDal>();
        services.AddScoped<IBackEntryDal, BackEntryDal>();
        services.AddScoped<IRetentionDal, RetentionDal>();
        services.AddScoped<IConsentDal, ConsentDal>();
        services.AddScoped<IPublicityDal, PublicityDal>();
        services.AddScoped<IFindingDal, FindingDal>();
        services.AddScoped<IVehicleDal, VehicleDal>();
        services.AddScoped<IRelationshipDal, RelationshipDal>();
        services.AddScoped<IRelatedCaseDal, RelatedCaseDal>();
        services.AddScoped<IMatchDal, MatchDal>();
        services.AddScoped<IPersonMergeDal, PersonMergeDal>();
        services.AddScoped<IPepDal, PepDal>();
        services.AddScoped<IPepRecordDal, PepRecordDal>();
        services.AddScoped<IPepNoteDal, PepNoteDal>();
        services.AddScoped<IPepConsolidatedDal, PepConsolidatedDal>();
        services.AddScoped<IReportDal, ReportDal>();
        services.AddScoped<ITimeDal, TimeDal>();
        services.AddScoped<IFeedbackDal, FeedbackDal>();
        services.AddScoped<IOrganizationDal, OrganizationDal>();
        services.AddScoped<IProfessionalDal, ProfessionalDal>();
        services.AddScoped<IProfessionalReportDal, ProfessionalReportDal>();
        services.AddScoped<IFullExportDal, FullExportDal>();
        services.AddScoped<IReferralDal, ReferralDal>();
        services.AddScoped<ICaseLookupDal, CaseLookupDal>();
        services.AddScoped<ITipCaseDal, TipCaseDal>();
        services.AddScoped<ISecondFactorDal, SecondFactorDal>();
        return services;
    }

    /// <summary>
    /// Connections the application's pool may open, per app instance, unless the connection
    /// string sets its own limit. Npgsql's default (100) is more than a small server allows: an
    /// Azure Burstable B1ms accepts about 50 in all, and the access log has a pool of its own.
    /// </summary>
    public const int AppMaxPoolSize = 20;

    /// <summary>Connections the access log's pool may open, per app instance (each write is one short statement).</summary>
    public const int AuditMaxPoolSize = 5;

    /// <summary>
    /// The connection string with <paramref name="maxPoolSize"/> as its pool limit, unless it
    /// already sets one. A minimum pool size above the limit is lowered to it (Npgsql refuses a
    /// minimum above the maximum); set both in the connection string to keep a larger minimum.
    /// </summary>
    public static string WithPoolLimit(string connectionString, int maxPoolSize)
    {
        if (SetsPoolLimit(connectionString))
            return connectionString;
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.MaxPoolSize = maxPoolSize;
        if (builder.MinPoolSize > maxPoolSize)
            builder.MinPoolSize = maxPoolSize;
        return builder.ConnectionString;
    }

    private static bool SetsPoolLimit(string connectionString)
    {
        var keys = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString }.Keys;
        foreach (string key in keys)
        {
            var name = key.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (name.Equals("MaxPoolSize", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MaximumPoolSize", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
