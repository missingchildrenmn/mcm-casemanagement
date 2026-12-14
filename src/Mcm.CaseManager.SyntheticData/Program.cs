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
    Console.WriteLine(result.Users == 0 && result.People == 0 && result.Inquiries == 0 && result.Tasks == 0 && result.Tags == 0 && result.TeamMembers == 0 && result.Trainings == 0 && result.Screenings == 0 && result.References == 0 && result.Incidents == 0 && result.Milestones == 0 && result.Participants == 0 && result.CaseTags == 0 && result.Professionals == 0 && result.CaseActivities == 0 && result.Referrals == 0
        ? "The database already has users, people, inquiries, tasks, tags, team members, trainings, screenings, incidents, milestones, case participants, case tags, professionals, case activities and referrals; nothing added."
        : $"Added {result.Users} synthetic users, {result.Cases} cases, {result.Assignments} assignments, {result.People} people, " +
          $"{result.Inquiries} inquiries, {result.Activities} activities, {result.Tasks} tasks, {result.Files} files, {result.Tags} tags, {result.TeamMembers} team members, {result.Trainings} trainings, {result.Screenings} screenings, {result.References} references, {result.Incidents} incidents, {result.Milestones} milestones, {result.Participants} case participants, {result.CaseTags} case tags, {result.Professionals} professionals, {result.CaseActivities} case activities and {result.Referrals} referrals.");
    return 0;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
