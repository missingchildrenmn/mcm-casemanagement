using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Incidents and reprimands (TEAM-26, TEAM-27), milestones (TEAM-29) and the member timeline (TEAM-28, TEAM-30).</summary>
[TestClass]
public sealed class MemberTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task LinkUserAsync(Guid userId, Guid? personId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId }));
        await s.CommitAsync();
    }

    private static async Task<Guid> NewTeamMemberAsync(string given, string family)
    {
        var person = await TestData.CreatePersonAsync(given, family);
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
            SELECT @person, id, DATE '2025-03-01' FROM mcm.affiliation_type WHERE name = 'Volunteer'
            """, new { person }));
        await s.CommitAsync();
        return person;
    }

    private static async Task<IncidentRecordsEdit> AddIncidentAsync(CslaTestHost host, Guid person, string type, string description,
        string? caseNumber = null)
    {
        var records = await host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person);
        var types = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.IncidentTypes);
        var row = await host.GetChildDataPortal<PersonIncidentEdit>().CreateChildAsync();
        var t = types.Single(x => x.Name == type);
        row.SetType(t.Id, t.Name);
        row.OccurredOn = new DateTime(2026, 6, 3);
        row.Description = description;
        row.ReportedBy = "Coordinator";
        row.CaseNumber = caseNumber;
        records.Incidents.Add(row);
        Assert.IsTrue(records.IsSavable, string.Join("; ", row.BrokenRulesCollection.Select(b => b.Description)));
        return await records.SaveAsync();
    }

    private static async Task AddMilestoneAsync(CslaTestHost host, Guid person, string type, DateTime on, string? note = null)
    {
        var records = await host.GetDataPortal<MilestoneRecordsEdit>().PortalFetchAsync(person);
        var types = await host.GetDataPortal<TeamChoiceList>().PortalFetchAsync(TeamChoiceKind.MilestoneTypes);
        var row = await host.GetChildDataPortal<PersonMilestoneEdit>().CreateChildAsync();
        var t = types.Single(x => x.Name == type);
        row.SetType(t.Id, t.Name);
        row.OccurredOn = on;
        row.Note = note;
        records.Milestones.Add(row);
        records = await records.SaveAsync();
        Assert.IsTrue(records.Milestones.Count > 0);
    }

    [TestMethod]
    public async Task ADirectorRecordsAndCorrectsAnIncidentAndNothingIsDeleted()
    {
        var person = await NewTeamMemberAsync("Evangeline", Unique("Thornbury"));
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var records = await AddIncidentAsync(host, person, "Verbal warning", "Arrived late to a search briefing.");
        var row = records.Incidents.Single();

        // A correction is an edit; the earlier text stays in the change log.
        records = await host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person);
        row = records.Incidents.Single();
        row.Description = "Arrived 40 minutes late to a search briefing.";
        row.Status = IncidentStatus.Resolved;
        Assert.IsFalse(records.IsSavable, "a resolved entry needs its date");
        row.ResolvedOn = new DateTime(2026, 6, 10);
        records = await records.SaveAsync();
        var id = records.Incidents.Single().Id;

        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.person_incident' AND record_id = @id
                                 AND operation = 'update' AND old_values ->> 'description' = 'Arrived late to a search briefing.')
                """, new { id })));
            // The application's login can't delete one.
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => s.Connection.ExecuteAsync(s.Command(
                "DELETE FROM mcm.person_incident WHERE id = @id", new { id })));
        }

        records = await host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person);
        records.Incidents.RemoveAt(0);
        var refused = await Assert.ThrowsAsync<DataPortalException>(() => records.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(refused.BusinessException);
    }

    /// <summary>TEAM-27: Directors only, never their own; the member never sees theirs; every view logged.</summary>
    [TestMethod]
    public async Task IncidentsAreForDirectorsOnly()
    {
        var person = await NewTeamMemberAsync("Hieronyma", Unique("Pellworth"));
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
            await AddIncidentAsync(host, person, "Incident", "Shared a flyer before the family approved its wording.");

        var self = await TestData.CreateUserAsync("intake");
        await LinkUserAsync(self, person);
        await using (var host = HostFor(await SignInAsync(self)))
        {
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person));
            var own = await host.GetDataPortal<MemberTimeline>().PortalFetchAsync(Guid.Empty);
            Assert.IsFalse(own.Any(e => e.Kind == TimelineKinds.Incident), "members never see their own incidents");
        }
        Assert.IsNull(await new Mcm.CaseManager.Dal.Postgres.MemberDal(TestDatabase.SessionsFor(self)).GetIncidentsAsync(person));
        await LinkUserAsync(self, null);

        var ownDirector = await TestData.CreateUserAsync("director");
        await LinkUserAsync(ownDirector, person);
        await using (var host = HostFor(await SignInAsync(ownDirector)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
        }
        await LinkUserAsync(ownDirector, null);

        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
                SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'view'
                                 AND detail = 'incidents and reprimands' AND record_ids @> ARRAY[@person]::uuid[])
                """, new { director, person })));
        }

        // Not for someone who was never on the team.
        var client = await TestData.CreatePersonAsync("Clientia", Unique("Ordinary"));
        await using (var host = HostFor(await SignInAsync(director)))
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(client));
    }

    /// <summary>A case link is for reference only: it doesn't show the entry to the case's workers (TEAM-26).</summary>
    [TestMethod]
    public async Task AnIncidentCanNameACaseByNumber()
    {
        var person = await NewTeamMemberAsync("Ottoline", Unique("Grimsby"));
        var director = await TestData.CreateUserAsync("director");
        var caseId = await TestData.CreateCaseAsync();
        string number;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            number = await s.Connection.ExecuteScalarAsync<string>(s.Command("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId }))
                ?? throw new InvalidOperationException("no case");
        }
        await using var host = HostFor(await SignInAsync(director));
        var records = await AddIncidentAsync(host, person, "Incident", "Used a personal email address for a case message.", number);
        Assert.AreEqual(number, records.Incidents.Single().CaseNumber);

        var again = await host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person);
        again.Incidents[0].CaseNumber = "NO-SUCH-CASE";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => again.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    /// <summary>TEAM-28, TEAM-30: Directors see everything; the member sees positions, trainings and milestones.</summary>
    [TestMethod]
    public async Task TheTimelineShowsEachViewWhatItMay()
    {
        var person = await NewTeamMemberAsync("Philippa", Unique("Ravenscroft"));
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await AddIncidentAsync(host, person, "Written reprimand", "Missed two scheduled shifts without telling the coordinator.");
            await AddMilestoneAsync(host, person, "Completed onboarding", new DateTime(2025, 3, 20), "Synthetic note");
            var screenings = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
            var types = await host.GetDataPortal<ScreeningTypeList>().PortalFetchAsync();
            var row = await host.GetChildDataPortal<PersonScreeningEdit>().CreateChildAsync();
            row.SetType(types[0].Id, types[0].Name, null);
            row.Status = ScreeningStatus.Cleared;
            row.CompletedOn = new DateTime(2025, 3, 10);
            screenings.Screenings.Add(row);
            screenings = await screenings.SaveAsync();

            var full = await host.GetDataPortal<MemberTimeline>().PortalFetchAsync(person);
            var kinds = full.Select(e => e.Kind).Distinct().ToList();
            CollectionAssert.IsSubsetOf(new[] { TimelineKinds.Position, TimelineKinds.Incident, TimelineKinds.Milestone, TimelineKinds.Screening }, kinds);
            Assert.AreEqual("Started as Volunteer", full[0].What, "oldest first");
            CollectionAssert.AreEqual(full.OrderBy(e => e.On).Select(e => e.On).ToList(), full.Select(e => e.On).ToList());
        }

        var self = await TestData.CreateUserAsync("reporter");
        await LinkUserAsync(self, person);
        await using (var host = HostFor(await SignInAsync(self)))
        {
            var own = await host.GetDataPortal<MemberTimeline>().PortalFetchAsync(Guid.Empty);
            Assert.IsTrue(own.All(e => TimelineKinds.Own.Contains(e.Kind)), string.Join(", ", own.Select(e => e.Kind)));
            Assert.IsTrue(own.Any(e => e.Kind == TimelineKinds.Milestone));
            var milestones = await host.GetDataPortal<MilestoneRecordsEdit>().PortalFetchAsync(person);
            Assert.AreEqual("Completed onboarding", milestones.Milestones.Single().TypeName);
            milestones.Milestones[0].Note = "Changed by the member";
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => milestones.SaveAsync());
        }
        await LinkUserAsync(self, null);

        var other = await TestData.CreateUserAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(other)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<MemberTimeline>().PortalFetchAsync(person));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<MilestoneRecordsEdit>().PortalFetchAsync(person));
        }
    }

    [TestMethod]
    public async Task AnIncidentHoldsFilesOnlyDirectorsSee()
    {
        var person = await NewTeamMemberAsync("Seraphine", Unique("Underhill"));
        var director = await TestData.CreateUserAsync("director");
        Guid docId;
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var records = await AddIncidentAsync(host, person, "Written reprimand", "Missed two scheduled shifts without telling the coordinator.");
            var incidentId = records.Incidents.Single().Id;
            var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Incident, incidentId);
            var token = Guid.NewGuid();
            document.AttachFile(token, "reprimand.pdf", 4);
            Uploads.Register(token, director, new MemoryStream([1, 2, 3, 4]), 4);
            document = await document.SaveAsync();
            docId = document.Id;
            Assert.AreEqual(1, (await host.GetDataPortal<IncidentRecordsEdit>().PortalFetchAsync(person)).Incidents.Single().FileCount);
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync("document", docId);
            Assert.IsTrue(history.Any(h => h.NewValue?.StartsWith("Written reprimand, 2026-06-03 · Seraphine", StringComparison.Ordinal) == true));
        }
        var self = await TestData.CreateUserAsync("intake");
        await LinkUserAsync(self, person);
        await using (var host = HostFor(await SignInAsync(self)))
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<DocumentEdit>().PortalFetchAsync(docId));
        await LinkUserAsync(self, null);
    }
}
