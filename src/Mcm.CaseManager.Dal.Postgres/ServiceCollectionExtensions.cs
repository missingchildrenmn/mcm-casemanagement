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
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(appConnectionString).Build());
        services.AddKeyedSingleton(McmDataSources.Audit,
            (_, _) => new NpgsqlDataSourceBuilder(auditConnectionString ?? appConnectionString).Build());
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
}
