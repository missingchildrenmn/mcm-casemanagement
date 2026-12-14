using Mcm.CaseManager.SyntheticData;
using Npgsql;

// Usage: dotnet run --project src/Mcm.CaseManager.SyntheticData -- "<app connection string>"
// or set MCM_CONNECTION. Writes only to databases marked development or test.
var connectionString = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("MCM_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Give the application's connection string as the first argument, or set MCM_CONNECTION.");
    return 2;
}

await using var dataSource = NpgsqlDataSource.Create(connectionString);
try
{
    var result = await new SyntheticDataGenerator(dataSource).RunAsync();
    Console.WriteLine(result.Users == 0 && result.People == 0
        ? "The database already has users and people; nothing added."
        : $"Added {result.Users} synthetic users, {result.Cases} cases, {result.Assignments} assignments and {result.People} people.");
    return 0;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
