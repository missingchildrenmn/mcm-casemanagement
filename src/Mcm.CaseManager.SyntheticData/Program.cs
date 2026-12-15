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
    Console.WriteLine(result.AddedNothing
        ? "The database already has every kind of synthetic record; nothing added."
        : $"Added {result.Users} synthetic users, {result.Cases} cases, {result.Assignments} assignments, {result.People} people, " +
          $"{result.Inquiries} inquiries, {result.Activities} activities, {result.Tasks} tasks, {result.Files} files, {result.Tags} tags, {result.TeamMembers} team members, {result.Trainings} trainings, {result.Screenings} screenings, {result.References} references, {result.Incidents} incidents, {result.Milestones} milestones, {result.Participants} case participants, {result.CaseTags} case tags, {result.Professionals} professionals, {result.CaseActivities} case activities, {result.Referrals} referrals, " +
          $"{result.Relationships} relationships ({result.DoNotDisclose} person marked do-not-disclose), {result.TimeEntries} time entries and {result.Peps} PEP designations.");
    return 0;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
