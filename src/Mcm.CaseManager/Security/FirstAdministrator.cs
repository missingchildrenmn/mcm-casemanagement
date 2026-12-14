using Mcm.CaseManager.Business.Access;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using Npgsql;

namespace Mcm.CaseManager.Security;

/// <summary>
/// The first Administrator of a new deployment: nobody can approve a request until someone is
/// an Administrator, so the person who deploys runs, in the running app's container,
/// <c>dotnet Mcm.CaseManager.dll first-administrator-code "Their name"</c>. It prints a code
/// that works for one day; whoever uses it first, while there is still no active Administrator,
/// becomes the Administrator at once (and the Directors, once there are any, see it in the
/// change log and access review). Refused when an Administrator already exists.
/// </summary>
public static class FirstAdministrator
{
    public static async Task<int> PrintCodeAsync(IConfiguration configuration, string madeFor)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration.GetConnectionString("App");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await Console.Error.WriteLineAsync("ConnectionStrings:App is not set.");
            return 2;
        }

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var code = AccessCodes.Generate();
        try
        {
            var expires = await PostgresDal.ForSystem(dataSource).Access.CreateFirstAdministratorCodeAsync(madeFor, AccessCodes.Hash(code));
            Console.WriteLine($"First-administrator access code for {madeFor.Trim()}: {code}");
            Console.WriteLine($"It works once, until {expires:yyyy-MM-dd HH:mm} UTC. Sign in to the app with your Microsoft, Google or Apple account and enter it.");
            return 0;
        }
        catch (ChangeRefusedException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
    }
}
