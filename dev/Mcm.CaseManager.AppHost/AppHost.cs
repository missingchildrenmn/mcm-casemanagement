// Development only: `dotnet run --project dev/Mcm.CaseManager.AppHost` (needs Docker).
// The dashboard link in the output shows the app's traces, metrics and logs: Aspire sets
// OTEL_EXPORTER_OTLP_ENDPOINT, which turns the app's export on. The database holds synthetic
// data only; start "synthetic-data" from the dashboard to fill it.

using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// Development passwords, the same defaults as deploy/compose (synthetic data only).
const string ownerPassword = "dev-owner";
const string appPassword = "dev-app";

var postgres = builder.AddPostgres("postgres")
    .WithImageTag("18")
    // deploy/db/bootstrap.sql makes the mcm database, its logins and schemas on first start,
    // marked as a development database, exactly as the Compose setup does.
    .WithEnvironment("MCM_OWNER_PASSWORD", ownerPassword)
    .WithEnvironment("MCM_APP_PASSWORD", appPassword)
    .WithEnvironment("MCM_ENVIRONMENT", "development")
    .WithBindMount("../../deploy/db/bootstrap.sql", "/bootstrap/bootstrap.sql", isReadOnly: true)
    .WithBindMount("../../deploy/compose/initdb", "/docker-entrypoint-initdb.d", isReadOnly: true)
    // PostgreSQL 18's image keeps its data under /var/lib/postgresql (not .../data).
    .WithVolume("mcm-aspire-db", "/var/lib/postgresql")
    .WithLifetime(ContainerLifetime.Persistent);

var endpoint = postgres.GetEndpoint("tcp");
ReferenceExpression ConnectionString(string user, string password) => ReferenceExpression.Create(
    $"Host={endpoint.Property(EndpointProperty.Host)};Port={endpoint.Property(EndpointProperty.Port)};Database=mcm;Username={user};Password={password}");

var app = builder.AddDotnetProject("app", "../../src/Mcm.CaseManager/Mcm.CaseManager.csproj")
    .WithEnvironment("ConnectionStrings__App", ConnectionString("mcm_app", appPassword))
    .WithEnvironment("ConnectionStrings__Migrations", ConnectionString("mcm_owner", ownerPassword))
    .WithEnvironment("DevSignIn__Enabled", "true")
    .WithEnvironment("Mail__PickupDirectory", Path.Combine(Path.GetTempPath(), "mcm-mail"))
    .WithHttpHealthCheck("/readyz")
    .WaitFor(postgres);

// Fills the database with synthetic records; started from the dashboard, after the app has
// applied the migrations.
builder.AddDotnetProject("synthetic-data", "../../src/Mcm.CaseManager.SyntheticData/Mcm.CaseManager.SyntheticData.csproj")
    .WithEnvironment("MCM_CONNECTION", ConnectionString("mcm_app", appPassword))
    .WaitFor(app)
    .WithExplicitStart();

await builder.Build().RunAsync();