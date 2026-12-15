using Csla;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>Trainings and certifications (TEAM-13 to TEAM-15), position minimums (TEAM-16) and the compliance report (TEAM-24).</summary>
[TestClass]
public sealed class TrainingTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task LinkUserAsync(Guid userId, Guid? personId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId }));
        await s.CommitAsync();
    }

    /// <summary>Adds a training as a fresh Director; the expiry follows the standard validity unless given.</summary>
    private static async Task AddTrainingAsync(Guid personId, string training, DateTime completed, DateTime? expires = null)
    {
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var records = await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(personId);
        var types = await host.GetDataPortal<TrainingTypeList>().PortalFetchAsync();
        var type = types.Single(t => t.Name == training);
        var row = await host.GetChildDataPortal<PersonTrainingEdit>().CreateChildAsync();
        row.CompletedOn = completed;
        row.ExpiresOn = expires;
        row.SetType(type.Id, type.Name, type.Kind, type.ValidityMonths);
        records.Trainings.Add(row);
        Assert.IsTrue(records.IsSavable, records.BrokenRulesCollection.ToString());
        records = await records.SaveAsync();
    }

    private static async Task<Guid> NewPositionAsync(params string[] requires)
    {
        var admin = await TestData.CreateUserAsync("administrator");
        Guid id;
        await using (var host = HostFor(await SignInAsync(admin)))
        {
            var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.AffiliationTypes);
            item.Name = Unique("Position ");
            id = (await item.SaveAsync()).Id;
        }
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var types = await directorHost.GetDataPortal<TrainingTypeList>().PortalFetchAsync();
        await directorHost.GetDataPortal<SetPositionRequirementsCommand>().PortalExecuteAsync(
            id, string.Join(",", requires.Select(r => types.Single(t => t.Name == r).Id)));
        return id;
    }

    private static async Task HoldAsync(Guid personId, Guid positionId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command(
            "INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on) VALUES (@personId, @positionId, current_date - 30)",
            new { personId, positionId }));
        await s.CommitAsync();
    }

    [TestMethod]
    public async Task ADirectorRecordsATrainingAndItsExpiryFollowsTheStandardValidity()
    {
        var person = await TestData.CreatePersonAsync("Ambrosine", Unique("Kettering"));
        await AddTrainingAsync(person, "Mandated reporter", new DateTime(2026, 3, 10));
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var row = (await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person)).Trainings.Single();
        Assert.AreEqual(new DateTime(2028, 3, 10), row.ExpiresOn);
        Assert.AreEqual(TrainingStatus.Current, row.Status);
        Assert.AreEqual("certification", row.Kind);
    }

    /// <summary>TEAM-14: the person sees their own in full; others don't see the details at all; only Directors change them.</summary>
    [TestMethod]
    public async Task OnlyDirectorsAndThePersonSeeTrainingDetails()
    {
        var person = await TestData.CreatePersonAsync("Bartholomea", Unique("Lindqvist"));
        await AddTrainingAsync(person, "Trauma-informed care", new DateTime(2025, 9, 1));
        var self = await TestData.CreateUserAsync("reporter");
        await LinkUserAsync(self, person);

        await using (var host = HostFor(await SignInAsync(self)))
        {
            var mine = await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(Guid.Empty);
            Assert.AreEqual(person, mine.PersonId);
            Assert.AreEqual("Trauma-informed care", mine.Trainings.Single().TypeName);
            mine.Trainings[0].Notes = "Changed by the person";
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => mine.SaveAsync());
        }

        var other = await TestData.CreateUserAsync("intake");
        await using (var host = HostFor(await SignInAsync(other)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
        }

        // A Director can't change their own.
        var director = await TestData.CreateUserAsync("director");
        await LinkUserAsync(self, null);
        await LinkUserAsync(director, person);
        await using var own = HostFor(await SignInAsync(director));
        var records = await own.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
        records.Trainings[0].Notes = "Changed by themselves";
        var refused = await Assert.ThrowsAsync<DataPortalException>(() => records.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(refused.BusinessException);

        var dal = new Mcm.CaseManager.Dal.Postgres.TrainingDal(TestDatabase.SessionsFor(other));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.InsertAsync(person,
            new PersonTrainingData(Guid.Empty, records.Trainings[0].TrainingTypeId, "x", "training", new DateOnly(2026, 1, 1), null, null, null, null)));
    }

    [TestMethod]
    public async Task ATrainingCannotExpireBeforeItIsCompleted()
    {
        var director = await TestData.CreateUserAsync("director");
        var person = await TestData.CreatePersonAsync("Cosima", Unique("Bramley"));
        await using var host = HostFor(await SignInAsync(director));
        var records = await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
        var types = await host.GetDataPortal<TrainingTypeList>().PortalFetchAsync();
        var row = await host.GetChildDataPortal<PersonTrainingEdit>().CreateChildAsync();
        row.SetType(types[0].Id, types[0].Name, types[0].Kind, null);
        row.CompletedOn = new DateTime(2026, 5, 1);
        row.ExpiresOn = new DateTime(2026, 4, 1);
        records.Trainings.Add(row);
        Assert.IsFalse(records.IsSavable);
    }

    /// <summary>TEAM-16, TEAM-24: minimums apply to everyone in the position; each is current, expiring, expired or missing.</summary>
    [TestMethod]
    public async Task TheComplianceReportMarksEachRequirement()
    {
        var position = await NewPositionAsync("Volunteer orientation", "Mandated reporter");
        var family = Unique("Compliant");
        var good = await TestData.CreatePersonAsync("Delphine", family);
        var lapsed = await TestData.CreatePersonAsync("Evelina", family);
        await HoldAsync(good, position);
        await HoldAsync(lapsed, position);
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        await AddTrainingAsync(good, "Volunteer orientation", today.AddDays(-100));
        await AddTrainingAsync(good, "Mandated reporter", today.AddDays(-700), today.AddDays(10));
        await AddTrainingAsync(lapsed, "Mandated reporter", today.AddDays(-800), today.AddDays(-5));
        // A renewal counts, not the earlier record.
        await AddTrainingAsync(lapsed, "Volunteer orientation", today.AddDays(-50));

        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var portal = host.GetDataPortal<ComplianceReport>();
        var report = await portal.PortalFetchAsync(position, family, string.Empty, string.Empty, false);
        Assert.HasCount(4, report);
        Assert.AreEqual(TrainingStatus.Expiring, report.Single(r => r.PersonId == good && r.TrainingName == "Mandated reporter").Status);
        Assert.AreEqual(TrainingStatus.Expired, report.Single(r => r.PersonId == lapsed && r.TrainingName == "Mandated reporter").Status);
        Assert.IsTrue(report.Where(r => r.PersonId == good).All(r => r.PersonInCompliance));
        Assert.IsTrue(report.Where(r => r.PersonId == lapsed).All(r => !r.PersonInCompliance));

        Assert.IsTrue((await portal.PortalFetchAsync(position, family, string.Empty, "out", false)).All(r => r.PersonId == lapsed));
        Assert.AreEqual(lapsed, (await portal.PortalFetchAsync(position, family, TrainingStatus.Expired, string.Empty, false)).Single().PersonId);

        // Removing a requirement takes effect for everyone at once.
        var types = await host.GetDataPortal<TrainingTypeList>().PortalFetchAsync();
        await host.GetDataPortal<SetPositionRequirementsCommand>().PortalExecuteAsync(position, types.Single(t => t.Name == "Volunteer orientation").Id.ToString());
        var after = await portal.PortalFetchAsync(position, family, string.Empty, string.Empty, false);
        Assert.HasCount(2, after);
        Assert.IsTrue(after.All(r => r.PersonInCompliance));

        // Missing: someone in the position with nothing recorded.
        var newcomer = await TestData.CreatePersonAsync("Florian", family);
        await HoldAsync(newcomer, position);
        Assert.AreEqual(TrainingStatus.Missing, (await portal.PortalFetchAsync(position, family, TrainingStatus.Missing, string.Empty, false)).Single().Status);

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'report' AND detail LIKE 'compliance report:%')",
            new { director }));
    }

    /// <summary>TEAM-24 export: Directors with the Export permission only, logged as an export.</summary>
    [TestMethod]
    public async Task ExportingTheComplianceReportNeedsTheExportPermission()
    {
        var position = await NewPositionAsync("Volunteer orientation");
        var person = await TestData.CreatePersonAsync("=Gisela", Unique("Hartwell"));
        await HoldAsync(person, position);

        var plain = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(plain)))
        {
            var ex = await Assert.ThrowsAsync<DataPortalException>(
                () => host.GetDataPortal<ComplianceReport>().PortalFetchAsync(position, string.Empty, string.Empty, string.Empty, true));
            Assert.IsInstanceOfType<Csla.Security.SecurityException>(ex.BusinessException);
        }

        var exporter = await TestData.CreateUserAsync("director", "export");
        await using var exportHost = HostFor(await SignInAsync(exporter));
        var report = await exportHost.GetDataPortal<ComplianceReport>().PortalFetchAsync(position, string.Empty, string.Empty, string.Empty, true);
        var csv = report.ToCsv();
        StringAssert.StartsWith(csv, "Person,Position,Training or certification,Status");
        StringAssert.Contains(csv, "\"'=Gisela", "a leading = can't run as a spreadsheet formula");
        StringAssert.Contains(csv, "\"Missing\"");

        var intake = await TestData.CreateUserAsync("intake");
        await using var intakeHost = HostFor(await SignInAsync(intake));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(
            () => intakeHost.GetDataPortal<ComplianceReport>().PortalFetchAsync(position, string.Empty, string.Empty, string.Empty, false));

        await using var connection = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.IsTrue(await connection.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @exporter AND action = 'export' AND @person = ANY(record_ids))",
            new { exporter, person }));
    }

    /// <summary>TEAM-14, TEAM-16: the directory names current trainings only, and finds people by training.</summary>
    [TestMethod]
    public async Task TheDirectoryShowsAndFindsCurrentTrainings()
    {
        var family = Unique("Trained");
        var current = await TestData.CreatePersonAsync("Hesper", family);
        var lapsed = await TestData.CreatePersonAsync("Ignatius", family);
        var volunteer = await TestData.CreatePersonAsync("Placeholder", "x");
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id)
                SELECT p, (SELECT id FROM mcm.affiliation_type WHERE name = 'Volunteer') FROM unnest(@people) AS p
                """, new { people = new[] { current, lapsed } }));
            await s.CommitAsync();
        }
        // MCM's date (America/Chicago), as the app decides what has expired: UTC is a day ahead in the evening.
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        await AddTrainingAsync(current, "CPR and first aid", today.AddDays(-30));
        await AddTrainingAsync(lapsed, "CPR and first aid", today.AddDays(-900), today.AddDays(-1));

        var reporter = await TestData.CreateUserAsync("reporter");
        await using var host = HostFor(await SignInAsync(reporter));
        var cpr = (await host.GetDataPortal<TrainingTypeList>().PortalFetchAsync()).Single(t => t.Name == "CPR and first aid").Id;
        var all = await host.GetDataPortal<TeamDirectory>().PortalFetchAsync(Guid.Empty, false, Guid.Empty, family, Guid.Empty);
        Assert.AreEqual("CPR and first aid", all.Single(m => m.PersonId == current).Trainings);
        Assert.IsNull(all.Single(m => m.PersonId == lapsed).Trainings);
        var found = await host.GetDataPortal<TeamDirectory>().PortalFetchAsync(Guid.Empty, false, Guid.Empty, family, cpr);
        Assert.AreEqual(current, found.Single().PersonId);
        Assert.AreNotEqual(Guid.Empty, volunteer);
    }

    /// <summary>TEAM-15: the Administrator sets the reminder period; My work lists what is due.</summary>
    [TestMethod]
    public async Task TheReminderPeriodDecidesWhatIsExpiringSoon()
    {
        var person = await TestData.CreatePersonAsync("Jessamy", Unique("Quarles"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id) SELECT @person, id FROM mcm.affiliation_type WHERE name = 'Volunteer'",
                new { person }));
            await s.CommitAsync();
        }
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        await AddTrainingAsync(person, "CPR and first aid", today.AddDays(-600), today.AddDays(45));

        var admin = await TestData.CreateUserAsync("administrator");
        await using var adminHost = HostFor(await SignInAsync(admin));
        var settings = await adminHost.GetDataPortal<SettingsEdit>().PortalFetchAsync();
        var before = settings.TrainingReminderDays;
        try
        {
            settings.TrainingReminderDays = 30;
            settings = await settings.SaveAsync();
            var director = await TestData.CreateUserAsync("director");
            await using (var host = HostFor(await SignInAsync(director)))
                Assert.IsFalse((await host.GetDataPortal<ExpiringTrainingList>().PortalFetchAsync()).Any(e => e.PersonId == person));

            settings.TrainingReminderDays = 60;
            settings = await settings.SaveAsync();
            await using (var host = HostFor(await SignInAsync(director)))
            {
                var due = (await host.GetDataPortal<ExpiringTrainingList>().PortalFetchAsync()).Single(e => e.PersonId == person);
                Assert.AreEqual(TrainingStatus.Expiring, due.Status);
            }

            // Someone else sees only their own.
            var self = await TestData.CreateUserAsync("intake");
            await LinkUserAsync(self, person);
            var bystander = await TestData.CreateUserAsync("intake");
            await using (var host = HostFor(await SignInAsync(self)))
                Assert.AreEqual(person, (await host.GetDataPortal<ExpiringTrainingList>().PortalFetchAsync()).Single().PersonId);
            await using (var host = HostFor(await SignInAsync(bystander)))
                Assert.IsEmpty(await host.GetDataPortal<ExpiringTrainingList>().PortalFetchAsync());

            settings.TrainingReminderDays = 999;
            Assert.IsFalse(settings.IsSavable);
        }
        finally
        {
            settings.TrainingReminderDays = before;
            if (settings.IsSavable)
                settings = await settings.SaveAsync();
        }

        var intake = await TestData.CreateUserAsync("intake");
        await using var intakeHost = HostFor(await SignInAsync(intake));
        await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => intakeHost.GetDataPortal<SettingsEdit>().PortalFetchAsync());
    }

    /// <summary>The latest completion counts, even when an older record has no expiry date.</summary>
    [TestMethod]
    public async Task TheNewestRecordCountsAndOlderOnesShowAsRenewed()
    {
        var position = await NewPositionAsync("CPR and first aid");
        var family = Unique("Renewer");
        var person = await TestData.CreatePersonAsync("Kestrel", family);
        await HoldAsync(person, position);
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        await AddTrainingAsync(person, "Volunteer orientation", today.AddDays(-10));
        // An old record entered without an expiry, then a renewal that has lapsed.
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_training (person_id, training_type_id, completed_on)
                SELECT @person, id, current_date - 1500 FROM mcm.training_type WHERE name = 'CPR and first aid'
                """, new { person }));
            await s.CommitAsync();
        }
        await AddTrainingAsync(person, "CPR and first aid", today.AddDays(-800), today.AddDays(-70));

        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var row = (await host.GetDataPortal<ComplianceReport>().PortalFetchAsync(position, family, string.Empty, string.Empty, false)).Single();
        Assert.AreEqual(TrainingStatus.Expired, row.Status);
        var records = await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
        CollectionAssert.AreEquivalent(new[] { TrainingStatus.Expired, TrainingStatus.Replaced },
            records.Trainings.Where(t => t.TypeName == "CPR and first aid").Select(t => t.Status).ToArray());
    }

    /// <summary>A second Director saving from a stale copy is told, not silently overwriting.</summary>
    [TestMethod]
    public async Task AStaleTrainingEditIsRefused()
    {
        var person = await TestData.CreatePersonAsync("Lorcan", Unique("Abernethy"));
        await AddTrainingAsync(person, "Volunteer orientation", new DateTime(2026, 1, 5));
        var a = await TestData.CreateUserAsync("director");
        var b = await TestData.CreateUserAsync("director");
        await using var hostA = HostFor(await SignInAsync(a));
        await using var hostB = HostFor(await SignInAsync(b));
        var first = await hostA.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
        var second = await hostB.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
        first.Trainings[0].Notes = "First";
        first = await first.SaveAsync();
        second.Trainings[0].Notes = "Second";
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => second.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
    }

    /// <summary>TEAM-14 in History: training rows show only to Directors and the person.</summary>
    [TestMethod]
    public async Task TrainingDetailsStayOutOfOthersHistory()
    {
        var person = await TestData.CreatePersonAsync("Marisol", Unique("Penrose"));
        await AddTrainingAsync(person, "Trauma-informed care", new DateTime(2026, 2, 2));
        var intake = await TestData.CreateUserAsync("intake");
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person);
            Assert.IsFalse(history.Any(h => h.What.Contains("training", StringComparison.Ordinal)));
        }
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var full = await directorHost.GetDataPortal<RecordHistory>().PortalFetchAsync(HistoryKinds.Person, person);
        Assert.IsTrue(full.Any(h => h.What == "Added training" && h.Field == "Training or certification" && h.NewValue == "Trauma-informed care"));
    }

    [TestMethod]
    public async Task CorrectingTheCompletionDateMovesAFilledInExpiry()
    {
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var row = await host.GetChildDataPortal<PersonTrainingEdit>().CreateChildAsync();
        row.SetType(Guid.NewGuid(), "Mandated reporter", "certification", 24);
        row.CompletedOn = new DateTime(2025, 1, 10);
        row.ApplyStandardExpiry(24);
        Assert.AreEqual(new DateTime(2027, 1, 10), row.ExpiresOn);
        row.CompletedOn = new DateTime(2024, 1, 10);
        row.ApplyStandardExpiry(24);
        Assert.AreEqual(new DateTime(2026, 1, 10), row.ExpiresOn);
        row.ExpiresOn = new DateTime(2026, 6, 30);
        row.CompletedOn = new DateTime(2024, 2, 1);
        row.ApplyStandardExpiry(24);
        Assert.AreEqual(new DateTime(2026, 6, 30), row.ExpiresOn, "an expiry typed by hand stays");

        var other = await host.GetChildDataPortal<PersonTrainingEdit>().CreateChildAsync();
        other.CompletedOn = new DateTime(2026, 1, 10);
        other.SetType(Guid.NewGuid(), "Mandated reporter", "certification", 24);
        Assert.AreEqual(new DateTime(2028, 1, 10), other.ExpiresOn);
        other.SetType(Guid.NewGuid(), "Volunteer orientation", "training", null);
        Assert.IsNull(other.ExpiresOn, "a training that doesn't expire takes back the filled-in date");
    }

    /// <summary>The directory, like the report, counts only the newest record of a training.</summary>
    [TestMethod]
    public async Task TheDirectoryIgnoresARecordSinceRenewedAndLapsed()
    {
        var family = Unique("Lapsed");
        var person = await TestData.CreatePersonAsync("Nimue", family);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id) SELECT @person, id FROM mcm.affiliation_type WHERE name = 'Volunteer';
                INSERT INTO mcm.person_training (person_id, training_type_id, completed_on)
                SELECT @person, id, current_date - 1500 FROM mcm.training_type WHERE name = 'CPR and first aid';
                """, new { person }));
            await s.CommitAsync();
        }
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow).ToDateTime(TimeOnly.MinValue);
        await AddTrainingAsync(person, "CPR and first aid", today.AddDays(-800), today.AddDays(-30));
        var reporter = await TestData.CreateUserAsync("reporter");
        await using var host = HostFor(await SignInAsync(reporter));
        var row = (await host.GetDataPortal<TeamDirectory>().PortalFetchAsync(Guid.Empty, false, Guid.Empty, family, Guid.Empty)).Single();
        Assert.IsNull(row.Trainings);
    }

    [TestMethod]
    public async Task TrainingTypesKeepTheirKindAndValidity()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.TrainingTypes);
        Assert.AreEqual("training", item.TrainingKind);
        item.Name = Unique("Water safety ");
        item.TrainingKind = "certification";
        item.ValidityMonths = 12;
        var id = (await item.SaveAsync()).Id;
        var fetched = await host.GetDataPortal<LookupItemEdit>().PortalFetchAsync(LookupLists.TrainingTypes, id);
        Assert.AreEqual("certification", fetched.TrainingKind);
        Assert.AreEqual(12, fetched.ValidityMonths);
        fetched.ValidityMonths = 0;
        Assert.IsFalse(fetched.IsSavable);
    }
}
