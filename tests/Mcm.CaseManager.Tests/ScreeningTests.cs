using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Business.Lists;
using Mcm.CaseManager.Business.Team;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Screenings (TEAM-17 to TEAM-20), reference letters (TEAM-22, TEAM-23) and files on team
/// records (certificate copies, results and letters).
/// </summary>
[TestClass]
public sealed class ScreeningTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task LinkUserAsync(Guid userId, Guid? personId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @personId WHERE id = @userId", new { personId, userId }));
        await s.CommitAsync();
    }

    /// <summary>A person holding the Volunteer position (a team position) from 30 days ago.</summary>
    internal static async Task<Guid> NewTeamMemberAsync(string given, string family)
    {
        var person = await TestData.CreatePersonAsync(given, family);
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("""
            INSERT INTO mcm.person_affiliation (person_id, affiliation_type_id, started_on)
            SELECT @person, id, current_date - 30 FROM mcm.affiliation_type WHERE name = 'Volunteer'
            """, new { person }));
        await s.CommitAsync();
        return person;
    }

    /// <summary>A new screening type, as the Administrator adds it.</summary>
    private static async Task<(Guid Id, string Name)> NewScreeningTypeAsync(int? validityMonths = null, bool required = false)
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var item = await host.GetDataPortal<LookupItemEdit>().PortalCreateAsync(LookupLists.ScreeningTypes);
        item.Name = Unique("Screening ");
        item.ValidityMonths = validityMonths;
        item.Required = required;
        item = await item.SaveAsync();
        return (item.Id, item.Name);
    }

    private static async Task<ScreeningRecordsEdit> AddScreeningAsync(CslaTestHost host, Guid person, string type, string status,
        DateTime? completed, DateTime? expires = null, string? reason = null)
    {
        var records = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
        var types = await host.GetDataPortal<ScreeningTypeList>().PortalFetchAsync();
        var t = types.Single(x => x.Name == type);
        var row = await host.GetChildDataPortal<PersonScreeningEdit>().CreateChildAsync();
        row.SetType(t.Id, t.Name, t.ValidityMonths);
        row.Status = status;
        row.Provider = "Synthetic Screening Service";
        row.CompletedOn = completed;
        row.ApplyStandardExpiry();
        if (expires is not null)
            row.ExpiresOn = expires;
        row.ExpiryReason = reason;
        records.Screenings.Add(row);
        Assert.IsTrue(records.IsSavable, records.BrokenRulesCollection.ToString() + string.Join("; ",
            records.Screenings.SelectMany(s => s.BrokenRulesCollection).Select(b => b.Description)));
        return await records.SaveAsync();
    }

    private static async Task AddReferencesAsync(CslaTestHost host, Guid person, int count)
    {
        var records = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
        for (var i = 0; i < count; i++)
        {
            var r = await host.GetChildDataPortal<PersonReferenceEdit>().CreateChildAsync();
            r.RefereeName = $"Referee {i} Example";
            r.Relationship = "Former supervisor";
            r.ReceivedOn = new DateTime(2026, 1, 5);
            r.CheckedOn = new DateTime(2026, 1, 9);
            records.References.Add(r);
        }
        records = await records.SaveAsync();
        Assert.IsTrue(records.References.Count >= count);
    }

    [TestMethod]
    public async Task ADirectorRecordsScreeningsAndReferences()
    {
        var person = await NewTeamMemberAsync("Wilhelmina", Unique("Osterhout"));
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        await AddScreeningAsync(host, person, "Criminal background check", ScreeningStatus.Cleared, new DateTime(2026, 2, 1));
        await AddReferencesAsync(host, person, 1);

        var records = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
        var screening = records.Screenings.Single();
        Assert.AreEqual(ScreeningStanding.Current, screening.Standing, "no validity yet: nothing expires (TEAM-19)");
        Assert.IsNull(screening.ExpiresOn);
        var reference = records.References.Single();
        Assert.AreEqual("Referee 0 Example", reference.RefereeName);
        Assert.IsNotNull(reference.CheckedByName, "whoever records the check date is recorded as the checker");
        Assert.AreEqual(2, records.ExpectedReferences);

        // A pending redo counts over the earlier one; the earlier one stays as history.
        await AddScreeningAsync(host, person, "Criminal background check", ScreeningStatus.Pending, null);
        records = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
        CollectionAssert.AreEquivalent(new[] { ScreeningStanding.Pending, ScreeningStanding.Replaced },
            records.Screenings.Select(s => s.Standing).ToArray());
    }

    /// <summary>TEAM-18, TEAM-22, TEAM-11: Directors only, never their own; the person sees only current or due.</summary>
    [TestMethod]
    public async Task OnlyDirectorsSeeScreeningsAndThePersonSeesOnlyCurrentOrDue()
    {
        var person = await NewTeamMemberAsync("Leopoldine", Unique("Varga"));
        var director = await TestData.CreateUserAsync("director");
        await using (var host = HostFor(await SignInAsync(director)))
        {
            await AddScreeningAsync(host, person, "Criminal background check", ScreeningStatus.Cleared, new DateTime(2026, 1, 15));
            await AddScreeningAsync(host, person, "Child abuse registry check", ScreeningStatus.NeedsReview, new DateTime(2026, 2, 15));
        }

        var intake = await TestData.CreateUserAsync("intake");
        await LinkUserAsync(intake, person);
        await using (var host = HostFor(await SignInAsync(intake)))
        {
            await Assert.ThrowsAsync<Csla.Security.SecurityException>(() => host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person));
            var own = await host.GetDataPortal<OwnScreeningList>().PortalFetchAsync();
            Assert.AreEqual(2, own.Count);
            Assert.IsTrue(own.Single(o => o.TypeName == "Criminal background check").IsCurrent);
            Assert.IsFalse(own.Single(o => o.TypeName == "Child abuse registry check").IsCurrent);
        }
        // The data layer refuses too, whatever the caller.
        var dal = new Mcm.CaseManager.Dal.Postgres.ScreeningDal(TestDatabase.SessionsFor(intake));
        Assert.IsNull(await dal.GetForPersonAsync(person));
        await Assert.ThrowsAsync<ChangeRefusedException>(() => dal.InsertReferenceAsync(person,
            new PersonReferenceData(Guid.Empty, "Someone Example", null, null, null, null, null, null)));

        // A Director can't see their own.
        await LinkUserAsync(intake, null);
        var ownDirector = await TestData.CreateUserAsync("director");
        await LinkUserAsync(ownDirector, person);
        await using var ownHost = HostFor(await SignInAsync(ownDirector));
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => ownHost.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
        var overview = await ownHost.GetDataPortal<ScreeningOverview>().PortalFetchAsync(string.Empty, string.Empty, string.Empty);
        Assert.IsFalse(overview.Any(r => r.PersonId == person), "their own row isn't in the overview");
    }

    /// <summary>TEAM-19: the expiry follows the type's validity; another date needs a reason.</summary>
    [TestMethod]
    public async Task AnExpiryOtherThanTheStandardNeedsAReason()
    {
        var withValidity = await NewScreeningTypeAsync(validityMonths: 24);
        var person = await NewTeamMemberAsync("Gottfried", Unique("Haverkamp"));
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));

        var records = await AddScreeningAsync(host, person, withValidity.Name, ScreeningStatus.Cleared, new DateTime(2026, 3, 1));
        var row = records.Screenings.Single();
        Assert.AreEqual(new DateTime(2028, 3, 1), row.ExpiresOn);

        row.ExpiresOn = new DateTime(2027, 3, 1);
        Assert.IsFalse(records.IsSavable, "a different expiry needs a reason");
        row.ExpiryReason = "The provider limits it to one year.";
        Assert.IsTrue(records.IsSavable);

        // A type without a validity: any expiry needs a reason.
        var noValidity = await NewScreeningTypeAsync();
        var fresh = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
        var types = await host.GetDataPortal<ScreeningTypeList>().PortalFetchAsync();
        var other = await host.GetChildDataPortal<PersonScreeningEdit>().CreateChildAsync();
        var t = types.Single(x => x.Id == noValidity.Id);
        other.SetType(t.Id, t.Name, t.ValidityMonths);
        other.Status = ScreeningStatus.Cleared;
        other.CompletedOn = new DateTime(2026, 3, 1);
        other.ExpiresOn = new DateTime(2027, 3, 1);
        fresh.Screenings.Add(other);
        Assert.IsFalse(fresh.IsSavable);

        // Cleared needs a completion date.
        other.ExpiresOn = null;
        other.CompletedOn = null;
        Assert.IsFalse(fresh.IsSavable);
        other.Status = ScreeningStatus.Pending;
        Assert.IsTrue(fresh.IsSavable, string.Join("; ", other.BrokenRulesCollection.Select(b => b.Description)));
    }

    /// <summary>TEAM-20, TEAM-23: flags missing, pending, expiring and expired, and too few references.</summary>
    [TestMethod]
    public async Task TheOverviewFlagsWhatNeedsAttention()
    {
        var family = Unique("Brightwater");
        var none = await NewTeamMemberAsync("Nobody", family);
        var good = await NewTeamMemberAsync("Allgood", family);
        var expiring = await NewTeamMemberAsync("Soonish", family);
        var required = await NewScreeningTypeAsync(required: true);
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));

        await AddScreeningAsync(host, good, "Criminal background check", ScreeningStatus.Cleared, new DateTime(2026, 1, 10));
        await AddScreeningAsync(host, good, required.Name, ScreeningStatus.Cleared, new DateTime(2026, 1, 10));
        await AddReferencesAsync(host, good, 2);
        var soon = McmTime.LocalDate(DateTimeOffset.UtcNow).AddDays(10).ToDateTime(TimeOnly.MinValue);
        await AddScreeningAsync(host, expiring, "Criminal background check", ScreeningStatus.Cleared, new DateTime(2025, 1, 10),
            soon, "Synthetic: the provider's validity.");
        await AddReferencesAsync(host, expiring, 2);

        var report = await host.GetDataPortal<ScreeningOverview>().PortalFetchAsync(family, string.Empty, string.Empty);
        // Nobody: one row for the required type they lack (missing), and too few references.
        var noneRows = report.Where(r => r.PersonId == none).ToList();
        Assert.IsTrue(noneRows.All(r => r.Standing == ScreeningStanding.Missing));
        Assert.IsTrue(noneRows.Single().TooFewReferences);
        Assert.IsTrue(noneRows[0].PersonNeedsAttention);
        Assert.IsFalse(report.Where(r => r.PersonId == good).Any(r => r.PersonNeedsAttention));
        var soonRows = report.Where(r => r.PersonId == expiring).ToList();
        Assert.IsTrue(soonRows.Any(r => r.Standing == ScreeningStanding.Expiring));
        Assert.IsTrue(soonRows.Any(r => r.Standing == ScreeningStanding.Missing && r.TypeName == required.Name));
        Assert.IsTrue(soonRows[0].PersonNeedsAttention);

        var flagged = await host.GetDataPortal<ScreeningOverview>().PortalFetchAsync(family, string.Empty, "flagged");
        CollectionAssert.AreEquivalent(new[] { none, expiring }, flagged.Select(r => r.PersonId).Distinct().ToArray());

        // A Director's renewal list includes the expiring screening.
        var renew = await host.GetDataPortal<ExpiringTrainingList>().PortalFetchAsync();
        Assert.IsTrue(renew.Any(r => r.PersonId == expiring && r.Kind == "screening"));

        // The report is access-logged.
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command("""
            SELECT EXISTS (SELECT 1 FROM audit.access_log WHERE user_id = @director AND action = 'report'
                             AND detail LIKE 'screening overview%' AND record_ids @> ARRAY[@none]::uuid[])
            """, new { director, none })));
        await s.CommitAsync();
    }

    /// <summary>A screening result is seen only by Directors; a certificate copy also by the person; neither is linked elsewhere.</summary>
    [TestMethod]
    public async Task FilesOnTeamRecordsStayWithThem()
    {
        var person = await NewTeamMemberAsync("Rosamund", Unique("Achterberg"));
        var director = await TestData.CreateUserAsync("director");
        Guid screeningId, resultId, certificateId;
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var records = await AddScreeningAsync(host, person, "Criminal background check", ScreeningStatus.Cleared, new DateTime(2026, 4, 1));
            screeningId = records.Screenings.Single().Id;
            resultId = (await UploadAsync(host, director, RecordRef.Screening, screeningId, "result.pdf")).Id;

            var trainings = await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person);
            var types = await host.GetDataPortal<TrainingTypeList>().PortalFetchAsync();
            var row = await host.GetChildDataPortal<PersonTrainingEdit>().CreateChildAsync();
            row.CompletedOn = new DateTime(2026, 4, 2);
            row.SetType(types[0].Id, types[0].Name, types[0].Kind, types[0].ValidityMonths);
            trainings.Trainings.Add(row);
            trainings = await trainings.SaveAsync();
            var trainingId = (await host.GetDataPortal<TrainingRecordsEdit>().PortalFetchAsync(person)).Trainings.Single().Id;
            certificateId = (await UploadAsync(host, director, RecordRef.Training, trainingId, "certificate.pdf")).Id;

            var team = await host.GetDataPortal<TeamRecordInfo>().PortalFetchAsync(RecordRef.Screening, screeningId);
            Assert.IsTrue(team.CanAddFiles);
            Assert.AreEqual(person, team.PersonId);
            Assert.AreEqual(1, (await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Screening, screeningId)).Count);
            var doc = await host.GetDataPortal<DocumentEdit>().PortalFetchAsync(resultId);
            Assert.AreEqual(RecordRef.Screening, doc.Links.Single().RecordKind);

            // Never linked anywhere else, and the record holding it is kept.
            var link = await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<DocumentLinkCommand>().PortalExecuteAsync(resultId, RecordRef.Person, person, true));
            Assert.IsInstanceOfType<ChangeRefusedException>(link.BusinessException);
            var withFile = await host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(person);
            Assert.AreEqual(1, withFile.Screenings.Single().FileCount);
            withFile.Screenings.RemoveAt(0);
            var kept = await Assert.ThrowsAsync<DataPortalException>(() => withFile.SaveAsync());
            Assert.IsInstanceOfType<ChangeRefusedException>(kept.BusinessException);
        }

        // The person: their certificate, not their screening result; and they can't add files.
        var self = await TestData.CreateUserAsync("intake");
        await LinkUserAsync(self, person);
        await using (var host = HostFor(await SignInAsync(self)))
        {
            var certificate = await host.GetDataPortal<DocumentEdit>().PortalFetchAsync(certificateId);
            Assert.AreEqual("certificate.pdf", certificate.FileName);
            Assert.IsFalse(certificate.CanEditDetails, "the person sees their certificate but doesn't change it");
            var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<DocumentEdit>().PortalFetchAsync(resultId));
            Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
            await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Screening, screeningId));
            await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<TeamRecordInfo>().PortalFetchAsync(RecordRef.Screening, screeningId));
        }
        await LinkUserAsync(self, null);

        // Anyone else: neither.
        var other = await TestData.CreateUserAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(other)))
        {
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<DocumentEdit>().PortalFetchAsync(certificateId));
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<DocumentEdit>().PortalFetchAsync(resultId));
        }

        // The file's history shows its link to Directors.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var history = await host.GetDataPortal<RecordHistory>().PortalFetchAsync("document", resultId);
            Assert.IsTrue(history.Any(h => h.What.Contains("file link", StringComparison.Ordinal)), string.Join(" | ", history.Select(h => h.What)));
            Assert.IsTrue(history.Any(h => h.NewValue?.StartsWith("Criminal background check · Rosamund", StringComparison.Ordinal) == true),
                "the team record is named, not shown as an id");
            var personHistory = await host.GetDataPortal<RecordHistory>().PortalFetchAsync("person", person);
            Assert.IsTrue(personHistory.Any(h => h.What.Contains("file link", StringComparison.Ordinal)), "the person's history includes files on their team records");
        }

        // The person's access report counts the files on their team records.
        var report = await new Mcm.CaseManager.Dal.Postgres.AuditReportDal(TestDatabase.SessionsFor(director))
            .GetRecordAccessReportAsync("person", person, null, null, null);
        Assert.IsTrue(report.Any(r => r.RecordIds.Contains(resultId)));

        // A Director never sees the result of their own screening (TEAM-11).
        var ownDirector = await TestData.CreateUserAsync("director");
        await LinkUserAsync(ownDirector, person);
        await using (var host = HostFor(await SignInAsync(ownDirector)))
        {
            await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<DocumentEdit>().PortalFetchAsync(resultId));
            await Assert.ThrowsAsync<DataPortalException>(() =>
                host.GetDataPortal<TeamRecordInfo>().PortalFetchAsync(RecordRef.Screening, screeningId));
            Assert.AreEqual("certificate.pdf", (await host.GetDataPortal<DocumentEdit>().PortalFetchAsync(certificateId)).FileName);
        }
        await LinkUserAsync(ownDirector, null);
    }

    /// <summary>Screenings and references are for team members only.</summary>
    [TestMethod]
    public async Task ScreeningsAreOnlyForTeamMembers()
    {
        // Someone on the team with nothing recorded is told one is due.
        var newcomer = await NewTeamMemberAsync("Neophyta", Unique("Freshwell"));
        var self = await TestData.CreateUserAsync("intake");
        await LinkUserAsync(self, newcomer);
        await using (var own = HostFor(await SignInAsync(self)))
        {
            var mine = await own.GetDataPortal<OwnScreeningList>().PortalFetchAsync();
            Assert.IsTrue(mine.Count > 0 && mine.All(m => !m.IsCurrent), "missing screenings show as due");
        }
        await LinkUserAsync(self, null);

        var client = await TestData.CreatePersonAsync("Clientia", Unique("Ordinary"));
        var director = await TestData.CreateUserAsync("director");
        await using var host = HostFor(await SignInAsync(director));
        var ex = await Assert.ThrowsAsync<DataPortalException>(() => host.GetDataPortal<ScreeningRecordsEdit>().PortalFetchAsync(client));
        Assert.IsInstanceOfType<RecordNotFoundException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task TheAdministratorSetsTheExpectedNumberOfReferences()
    {
        var admin = await TestData.CreateUserAsync("administrator");
        await using var host = HostFor(await SignInAsync(admin));
        var settings = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
        var before = settings.ExpectedReferences;
        settings.ExpectedReferences = 3;
        settings = await settings.SaveAsync();
        try
        {
            Assert.AreEqual(3, (await host.GetDataPortal<SettingsEdit>().PortalFetchAsync()).ExpectedReferences);
            settings.ExpectedReferences = 11;
            Assert.IsFalse(settings.IsSavable);
        }
        finally
        {
            var reset = await host.GetDataPortal<SettingsEdit>().PortalFetchAsync();
            reset.ExpectedReferences = before;
            reset = await reset.SaveAsync();
        }
    }

    private static async Task<DocumentEdit> UploadAsync(CslaTestHost host, Guid userId, string kind, Guid recordId, string fileName)
    {
        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(kind, recordId);
        var token = Guid.NewGuid();
        var bytes = new byte[] { 1, 2, 3, 4 };
        document.AttachFile(token, fileName, bytes.Length);
        document.Description = "Synthetic test file";
        Uploads.Register(token, userId, new MemoryStream(bytes), bytes.Length);
        return await document.SaveAsync();
    }
}
