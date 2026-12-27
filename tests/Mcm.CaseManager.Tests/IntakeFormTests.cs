using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Audit;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Inquiries;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Components.Inquiries;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// MCM's intake form on an inquiry (INQ-13, CASE-1): filled in over several calls, and carried to
/// the case when the intake is accepted. Everyone here is made up.
/// </summary>
[TestClass]
public sealed class IntakeFormTests
{
    private static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8];

    private static async Task<LookupInfo> TypeAsync(CslaTestHost host, string code)
        => (await host.GetDataPortal<LookupList>().PortalFetchAsync(LookupKind.InquiryTypes)).First(t => t.Code == code);

    private static async Task<InquiryEdit> NewIntakeAsync(CslaTestHost host, string family, string? caller = null)
    {
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.AboutName = "Sample " + family;
        q.AboutAge = "15";
        q.CallerName = caller;
        q.CallerPhone = caller is null ? null : "612-555-0142";
        q.StartIntake(await TypeAsync(host, InquiryValues.TypeIntake));
        return q;
    }

    private static async Task<IntakeEdit> DecideAsync(CslaTestHost host, Guid inquiryId)
    {
        var intake = await host.GetDataPortal<IntakeEdit>().PortalCreateAsync(inquiryId);
        intake.Reason = "Meets the criteria.";
        intake.OpeningCategoryId = (await host.GetDataPortal<CategoryChoiceList>().PortalFetchAsync())[0].Id;
        return intake;
    }

    /// <summary>Every detail the form has, each with its own value, so a mixed-up column shows.</summary>
    private static MissingPersonDetails FillAll(MissingPersonDetailsEdit details)
    {
        foreach (var property in typeof(MissingPersonDetailsEdit).GetProperties()
                     .Where(p => p.PropertyType == typeof(string) && p.SetMethod is { IsPublic: true }))
        {
            var yesNo = property.Name is "Glasses" or "ContactLenses" or "Braces" or "Retainer" or "PhotoAvailable";
            property.SetValue(details, yesNo ? "yes" : "Synthetic " + property.Name);
        }
        details.Glasses = "no";
        details.LastSeenAt = DateTimeOffset.UtcNow.AddDays(-2);
        return Read(details);
    }

    private static MissingPersonDetails Read(MissingPersonDetailsEdit details)
    {
        var values = new MissingPersonDetails { LastSeenAt = details.LastSeenAt is { } at ? new DateTimeOffset(at.Ticks / 10 * 10, at.Offset) : null };
        foreach (var property in typeof(MissingPersonDetails).GetProperties().Where(p => p.PropertyType == typeof(string)))
            property.SetValue(values, typeof(MissingPersonDetailsEdit).GetProperty(property.Name)!.GetValue(details));
        return values;
    }

    [TestMethod]
    public async Task TheFormIsFilledInOverSeveralCalls()
    {
        var first = await TestData.CreateUserAsync("intake");
        var second = await TestData.CreateUserAsync("intake");
        var family = Unique("Form");
        Guid id;
        MissingPersonDetails all;
        await using (var host = HostFor(await SignInAsync(first)))
        {
            // The first call: only an inquiry.
            var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
            q.AboutName = $"Sample Middle {family}";
            q.CallerName = "Example Aunt";
            q.CallerPhone = "612-555-0142";
            q = await q.SaveAsync();
            id = q.Id;
            Assert.IsFalse(await FormStoredAsync(id), "An untouched form isn't stored.");

            // It turns out to be an intake: the form starts from what the call gave.
            q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            q.StartIntake(await TypeAsync(host, InquiryValues.TypeIntake));
            Assert.AreEqual(InquiryValues.TypeIntake, q.TypeCode);
            Assert.AreEqual("Middle", q.IntakeForm.MiddleName);
            Assert.AreEqual(family, q.IntakeForm.FamilyName);
            Assert.AreEqual("Aunt", q.IntakeForm.RequesterFamilyName);
            Assert.AreEqual("612-555-0142", q.IntakeForm.RequesterPhone);
            all = FillAll(q.IntakeForm.Details);
            q.IntakeForm.MissingOn = DateTime.Today.AddDays(-2);
            var contact = await host.GetChildDataPortal<IntakeContactEdit>().CreateChildAsync();
            q.IntakeForm.Contacts.Add(contact);
            Assert.IsFalse(q.IsSavable, "A permitted contact needs a name.");
            contact.GivenName = "Example Neighbor";
            q = await q.SaveAsync();
            Assert.IsFalse(q.IsDirty);
        }
        await using (var host = HostFor(await SignInAsync(second)))
        {
            // A later call, taken by someone else.
            var q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            Assert.AreEqual("Not yet classified", q.FirstTypeName);
            Assert.AreEqual(all, Read(q.IntakeForm.Details));
            Assert.AreEqual(DateTime.Today.AddDays(-2), q.IntakeForm.MissingOn);
            Assert.AreEqual("Example Neighbor", q.IntakeForm.Contacts.Single().GivenName);
            q.IntakeForm.NcicNumber = "M000000001";
            q.IntakeForm.Contacts[0].Phone = "612-555-0143";
            q = await q.SaveAsync();

            // Only the details changing is still a change to the inquiry.
            q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            q.IntakeForm.Details.School = "Example High School";
            Assert.IsTrue(q.IsSavable);
            _ = await q.SaveAsync();

            // Changing the type keeps the form (INQ-2).
            q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            q.SetType(await TypeAsync(host, InquiryValues.TypeHelpRequest));
            q.IntakeForm.Contacts.RemoveAt(0);
            _ = await q.SaveAsync();
            q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            Assert.AreEqual("Example High School", q.IntakeForm.Details.School);
            Assert.AreEqual("M000000001", q.IntakeForm.NcicNumber);
            Assert.IsEmpty(q.IntakeForm.Contacts);

            // What is still to ask next time.
            var blank = IntakeFormText.Sections(q).SelectMany(s => s.Entries).Where(e => e.OnPaper && e.IsBlank).Select(e => e.Label).ToList();
            CollectionAssert.Contains(blank, "NCMEC number");
            CollectionAssert.DoesNotContain(blank, "NCIC number");
            CollectionAssert.DoesNotContain(blank, "School");
        }
    }

    [TestMethod]
    public async Task TwoPeopleSavingTheFormAtOnceDontOverwriteEachOther()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var id = (await (await NewIntakeAsync(host, Unique("Twice"))).SaveAsync()).Id;
        var one = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
        var two = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
        one.IntakeForm.Details.Height = "5 ft 4 in";
        _ = await one.SaveAsync();
        two.IntakeForm.Details.Weight = "120 lb";
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await two.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task AcceptingPutsTheWholeFormOnTheCase()
    {
        var user = await TestData.CreateUserAsync("intake");
        var director = await TestData.CreateUserAsync("director");
        var family = Unique("Whole");
        // Already recorded, with the same phone: accepting must not make a second record.
        var aunt = await TestData.CreatePersonAsync("Example", family + "aunt", phones: ["(612) 555-0142"]);
        Guid caseId, id;
        MissingPersonDetails all;
        await using (var host = HostFor(await SignInAsync(user)))
        {
            var q = await NewIntakeAsync(host, family, $"Example {family}aunt");
            var f = q.IntakeForm;
            all = FillAll(f.Details);
            f.Details.Sex = "Female";
            f.Details.GenderIdentity = null;
            f.MissingOn = DateTime.Today.AddDays(-3);
            f.BirthDate = new DateTime(2011, 5, 6);
            q.PoliceAgency = "Example Police";
            q.PoliceCaseNumber = "EX-26-777";
            f.OfficerName = "Detective Sample";
            f.OfficerPhone = "612-555-0150";
            f.AdditionalJurisdictions = "Example County";
            f.NcicNumber = "M000000002";
            f.NcmecNumber = "0000003";
            f.VehicleYear = "2014";
            f.VehicleMake = "Ford";
            f.VehiclePlate = "SYN 123";
            f.RequesterEmail = "aunt@example.org";
            f.RequesterRelation = "Aunt";
            var contact = await host.GetChildDataPortal<IntakeContactEdit>().CreateChildAsync();
            contact.GivenName = "Example";
            contact.FamilyName = family + "neighbor";
            contact.Address = "1 Example Street";
            contact.Relation = "Neighbor";
            f.Contacts.Add(contact);
            q = await q.SaveAsync();
            id = q.Id;

            var intake = await DecideAsync(host, id);
            Assert.AreEqual(DateTime.Today.AddDays(-3), intake.MissingSince);
            Assert.HasCount(3, intake.People);
            var requester = intake.People.Single(p => p.Kind == IntakePersonKinds.Requester);
            Assert.AreEqual(aunt, requester.Matches.Single().Id);
            Assert.IsFalse(intake.IsSavable, "Whether the requester is the person on record must be said.");
            intake.Decision = IntakeDecisions.Decline;
            Assert.IsTrue(intake.IsSavable, "A decline puts nobody on a case.");
            intake.Decision = IntakeDecisions.Accept;
            // The page enables its button from this event.
            var savable = false;
            intake.ChildChanged += (_, _) => savable = intake.IsSavable;
            requester.ChooseExisting(aunt, "Example");
            Assert.IsTrue(savable);
            Assert.IsTrue(intake.IsSavable);
            intake = await intake.SaveAsync();
            caseId = intake.CaseId!.Value;

            // The form is on the case now, and stays as it was.
            q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(id);
            Assert.IsTrue(q.IntakeForm.IsLocked);
            Assert.IsNotNull(q.HelpRequest.SubjectPersonId);
            q.Description = "The inquiry itself can still change.";
            q = await q.SaveAsync();
            q.IntakeForm.NcicNumber = "changed";
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await q.SaveAsync());
            Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
            var subject = c.Participants.Subjects.Single();
            Assert.AreEqual("Sample " + family, subject.PersonName);
            var reporting = c.Participants.Single(p => p.Role == ParticipantRoles.ReportingParty);
            Assert.AreEqual(aunt, reporting.PersonId);
            Assert.Contains("Aunt", reporting.Notes!);
            Assert.AreEqual($"Example {family}neighbor", c.Participants.Single(p => p.Role == ParticipantRoles.PermittedContact).PersonName);

            var profile = await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(caseId, subject.PersonId);
            Assert.IsNotNull(profile.ProfileId);
            Assert.AreEqual(all with { Sex = "Female", GenderIdentity = null }, Read(profile.Details));

            var person = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(subject.PersonId);
            Assert.AreEqual(new DateTime(2011, 5, 6), person.BirthDate);
            Assert.AreEqual("female", person.Gender);
            var requester = await host.GetDataPortal<PersonEdit>().PortalFetchAsync(aunt);
            CollectionAssert.AreEquivalent(new[] { "(612) 555-0142", "aunt@example.org" }, requester.ContactMethods.Select(m => m.Value).ToArray(),
                "The phone was there already in another format.");
            Assert.AreEqual("unknown", requester.ContactMethods.Single(m => m.Kind == "email").Safety);

            var vehicle = (await host.GetDataPortal<PersonVehicles>().PortalFetchAsync(subject.PersonId)).Vehicles.Single();
            Assert.AreEqual("2014 Ford", vehicle.Description);
            Assert.AreEqual("SYN 123", vehicle.Plate);

            CollectionAssert.AreEqual(new[] { "EX-26-777", "M000000002", "0000003" }, c.References.Select(r => r.ReferenceNumber).ToArray());
            Assert.Contains("Detective Sample", c.References[0].Notes!);
            Assert.Contains("Example County", c.References[0].Notes!);

            // The inquiry's history shows the form's changes (AUD-1).
            await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
            Assert.IsTrue(await s.Connection.ExecuteScalarAsync<bool>(s.Command(
                "SELECT EXISTS (SELECT 1 FROM audit.change_log WHERE table_name = 'mcm.inquiry_intake_form' AND user_id = @user AND new_values ->> 'inquiry_id' = @id)",
                new { user, id = id.ToString() })));
        }
    }

    [TestMethod]
    public async Task ACaseNeedsANameAndTheFormAsItWasSeen()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.SetType(await TypeAsync(host, InquiryValues.TypeIntake));
        q.IntakeForm.Details.Hair = "brown";
        q = await q.SaveAsync();
        var intake = await DecideAsync(host, q.Id);
        Assert.AreEqual(IntakeDecisions.NameNeeded, intake.NameNeeded);
        Assert.IsFalse(intake.IsSavable);

        q.IntakeForm.GivenName = "Sample";
        q.IntakeForm.FamilyName = Unique("Named");
        q = await q.SaveAsync();
        Assert.AreEqual(q.IntakeForm.FullName, q.AboutName, "The lists show the form's name when there is no other.");
        intake = await DecideAsync(host, q.Id);
        Assert.IsTrue(intake.IsSavable);

        // Someone adds a contact meanwhile: who that is hasn't been looked at.
        var contact = await host.GetChildDataPortal<IntakeContactEdit>().CreateChildAsync();
        contact.GivenName = "Later";
        q.IntakeForm.Contacts.Add(contact);
        q = await q.SaveAsync();
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await intake.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
        Assert.IsEmpty(await host.GetDataPortal<IntakeList>().PortalFetchAsync(q.Id));

        // The agency alone is kept, even before anyone has a case number (CASE-6).
        q.PoliceAgency = "Example Police";
        q.IntakeForm.VehicleColor = "blue";
        q = await q.SaveAsync();
        intake = await (await DecideAsync(host, q.Id)).SaveAsync();
        var director = await TestData.CreateUserAsync("director");
        await using var directorHost = HostFor(await SignInAsync(director));
        var c = await directorHost.GetDataPortal<CaseEdit>().PortalFetchAsync(intake.CaseId!.Value);
        Assert.AreEqual("Example Police", c.References.Single().Agency);
        Assert.AreEqual(string.Empty, c.References.Single().ReferenceNumber);
        var reference = await directorHost.GetDataPortal<ExternalReferenceEdit>().PortalFetchAsync(c.Id, c.References.Single().Id);
        reference.Notes = "Call the desk.";
        reference = await reference.SaveAsync();
        reference.Agency = null;
        Assert.IsFalse(reference.IsSavable);
        var vehicles = await directorHost.GetDataPortal<PersonVehicles>().PortalFetchAsync(c.Participants.Subjects.Single().PersonId);
        Assert.Contains("blue", vehicles.Vehicles.Single().Description);
    }

    [TestMethod]
    public async Task SomeoneWhoUsesTheAppIsntPutOnTheCaseByTheIntakeTeam()
    {
        var user = await TestData.CreateUserAsync("intake");
        var member = await TestData.CreateUserAsync("case_worker");
        var person = await TestData.CreatePersonAsync("Sample", Unique("Member"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @person WHERE id = @member", new { person, member }));
            await s.CommitAsync();
        }
        await using var host = HostFor(await SignInAsync(user));
        var q = await (await NewIntakeAsync(host, Unique("Team"), "Sample Member")).SaveAsync();
        var intake = await DecideAsync(host, q.Id);
        intake.People.Single(p => p.Kind == IntakePersonKinds.Requester).ChooseExisting(person, "Sample Member");
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await intake.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task AProtectedSourceDoesntGoOnTheForm()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.CallerName = "Sample Source";
        q.Tip.SourceProtected = true;
        q.StartIntake(await TypeAsync(host, InquiryValues.TypeIntake));
        Assert.IsTrue(string.IsNullOrEmpty(q.IntakeForm.RequesterGivenName));
        q.IntakeForm.GivenName = "Sample";
        q = await q.SaveAsync();
        q.IntakeForm.RequesterGivenName = "Sample Source";
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await q.SaveAsync());
        Assert.IsInstanceOfType<ChangeRefusedException>(ex.BusinessException);
        // Lifting the protection in the same save is fine.
        q.Tip.SourceProtected = false;
        _ = await q.SaveAsync();
    }

    [TestMethod]
    public async Task SomeoneOnTheFormTwiceIsOnePerson()
    {
        var user = await TestData.CreateUserAsync("intake");
        var family = Unique("Both");
        await using var host = HostFor(await SignInAsync(user));
        var q = await NewIntakeAsync(host, Unique("Child"), $"Example {family}");
        async Task AddAsync(string? phone)
        {
            var contact = await host.GetChildDataPortal<IntakeContactEdit>().CreateChildAsync();
            contact.GivenName = "example";
            contact.FamilyName = family;
            contact.Phone = phone;
            q.IntakeForm.Contacts.Add(contact);
        }
        await AddAsync("(612) 555-0142");
        await AddAsync(null);
        q = await q.SaveAsync();
        var intake = await DecideAsync(host, q.Id);
        var contacts = intake.People.Where(p => p.Kind == IntakePersonKinds.Permitted).ToList();
        Assert.AreEqual(IntakePersonEdit.Same, contacts[0].Choice, "The name and the phone are the requester's.");
        Assert.AreEqual(string.Empty, contacts[1].Choice);
        Assert.IsFalse(intake.IsSavable, "The same name alone has to be decided (PER-5).");
        contacts[1].ChooseSame();
        intake = await intake.SaveAsync();
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        Assert.AreEqual(1, await s.Connection.ExecuteScalarAsync<int>(s.Command("SELECT count(*) FROM mcm.person WHERE family_name = @family", new { family })));
        Assert.AreEqual(2, await s.Connection.ExecuteScalarAsync<int>(s.Command("""
            SELECT count(*) FROM mcm.case_participant cp JOIN mcm.person p ON p.id = cp.person_id
             WHERE cp.case_id = @caseId AND p.family_name = @family
            """, new { intake.CaseId, family })));
    }

    [TestMethod]
    public async Task ADecisionIsForThePeopleAsTheyWereShown()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var q = await (await NewIntakeAsync(host, Unique("Shown"), $"Example {Unique("First")}")).SaveAsync();
        var intake = await DecideAsync(host, q.Id);
        q.IntakeForm.RequesterFamilyName = Unique("Second");
        q = await q.SaveAsync();
        var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await intake.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);

        // And an inquiry page open since before the acceptance can't save over what it linked.
        _ = await (await DecideAsync(host, q.Id)).SaveAsync();
        q.HelpRequest.Priority = "high";
        ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await q.SaveAsync());
        Assert.IsInstanceOfType<ConcurrencyException>(ex.BusinessException);
    }

    [TestMethod]
    public async Task ChoosingTheTypeStartsTheFormAndNothingIsLeftBehind()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.SetType(await TypeAsync(host, InquiryValues.TypeIntake));
        q = await q.SaveAsync();
        Assert.AreEqual(IntakeDecisions.NameNeeded, (await DecideAsync(host, q.Id)).NameNeeded, "Nobody is named anywhere.");
        q.AboutName = "Sample " + Unique("Typed");
        q.CallerPhone = "612-555-0144";
        q = await q.SaveAsync();
        Assert.AreEqual(q.AboutName, q.IntakeForm.FullName);
        Assert.AreEqual("612-555-0144", q.IntakeForm.RequesterPhone);
        var intake = await DecideAsync(host, q.Id);
        Assert.AreEqual(IntakeDecisions.RequesterNameNeeded, intake.NameNeeded);
        Assert.IsFalse(intake.IsSavable, "A phone without a name would be lost.");

        // A caller linked to a person record is who the details are about.
        var caller = await TestData.CreatePersonAsync("Example", Unique("Linked"));
        q.SetCallerPerson(caller, "Example");
        q = await q.SaveAsync();
        intake = await DecideAsync(host, q.Id);
        var asker = intake.People.Single(p => p.Kind == IntakePersonKinds.Requester);
        Assert.IsFalse(asker.CanBeNew);
        Assert.ThrowsExactly<InvalidOperationException>(asker.ChooseNew);
        intake = await intake.SaveAsync();
        Assert.IsNotNull(intake.CaseId);
        Assert.AreEqual("612-555-0144", (await host.GetDataPortal<PersonEdit>().PortalFetchAsync(caller)).ContactMethods.Single().Value);
    }

    [TestMethod]
    public async Task ProtectingTheSourceLaterHidesTheRequester()
    {
        var director = await TestData.CreateUserAsync("director");
        var family = Unique("Hidden");
        await using var host = HostFor(await SignInAsync(director));
        var q = await (await NewIntakeAsync(host, Unique("Known"), $"Example {family}")).SaveAsync();
        _ = await (await DecideAsync(host, q.Id)).SaveAsync();
        q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(q.Id);
        q.Tip.SourceProtected = true;
        _ = await q.SaveAsync();
        q = await host.GetDataPortal<InquiryEdit>().PortalFetchAsync(q.Id);
        Assert.IsTrue(string.IsNullOrEmpty(q.IntakeForm.RequesterFamilyName));

        // The history still has the name for a Director, and not for one who can't see the source.
        async Task<string> HistoryAsync(Guid user) => string.Join(' ',
            ((await new Mcm.CaseManager.Dal.Postgres.AuditReportDal(TestDatabase.SessionsFor(user)).GetHistoryAsync(HistoryKinds.Inquiry, q.Id)) ?? [])
                .Select(e => e.OldValues + e.NewValues));
        Assert.Contains(family, await HistoryAsync(director));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            // Past the window in which the intake team sees a protected source.
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.inquiry SET recorded_at = now() - interval '5 days' WHERE id = @id", new { id = q.Id }));
            await s.CommitAsync();
        }
        var seen = await HistoryAsync(await TestData.CreateUserAsync("intake"));
        Assert.AreNotEqual(string.Empty, seen, "The inquiry itself can be seen.");
        Assert.DoesNotContain(family, seen);
    }

    [TestMethod]
    public async Task TheFormKeepsWhatTheUserTookOffAndNeverMixesPeopleUp()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        // The caller only passes on a message: taken off the form, they stay off.
        var q = await NewIntakeAsync(host, Unique("Cleared"), "Example Caller");
        (q.IntakeForm.RequesterGivenName, q.IntakeForm.RequesterFamilyName, q.IntakeForm.RequesterPhone) = (null, null, null);
        q = await q.SaveAsync();
        Assert.IsTrue(string.IsNullOrEmpty(q.IntakeForm.RequesterGivenName));
        Assert.IsTrue(string.IsNullOrEmpty(q.IntakeForm.RequesterPhone));

        // Someone else asks for assistance: the caller's phone isn't theirs.
        q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.SetType(await TypeAsync(host, InquiryValues.TypeIntake));
        (q.CallerName, q.CallerPhone) = ("Example Neighbor", "612-555-0142");
        (q.IntakeForm.RequesterGivenName, q.IntakeForm.RequesterFamilyName) = ("Example", "Mother");
        (q.IntakeForm.GivenName, q.IntakeForm.FamilyName) = ("Sample", "Persn");
        q = await q.SaveAsync();
        Assert.IsTrue(string.IsNullOrEmpty(q.IntakeForm.RequesterPhone));

        // A name corrected on the form is corrected in the lists.
        Assert.AreEqual("Sample Persn", q.AboutName);
        q.IntakeForm.FamilyName = "Person";
        q = await q.SaveAsync();
        Assert.AreEqual("Sample Person", q.AboutName);
        q.AboutName = "Sam";
        q.IntakeForm.FamilyName = "Personn";
        q = await q.SaveAsync();
        Assert.AreEqual("Sam", q.AboutName);
    }

    [TestMethod]
    public async Task ALaterIntakeBuildsOnWhatIsAlreadyRecorded()
    {
        var director = await TestData.CreateUserAsync("director");
        var family = Unique("Again");
        await using var host = HostFor(await SignInAsync(director));
        var q = await NewIntakeAsync(host, family);
        q.AboutAge = null;
        q.IntakeForm.Details.Height = "5 ft 4 in";
        q.IntakeForm.Details.Clothing = "Red jacket";
        q = await q.SaveAsync();
        var first = await (await DecideAsync(host, q.Id)).SaveAsync();
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(first.CaseId!.Value);
        var subject = c.Participants.Subjects.Single().PersonId;

        // The name alone is enough to ask (PER-5).
        q = await NewIntakeAsync(host, family);
        q.AboutAge = null;
        q = await q.SaveAsync();
        var intake = await DecideAsync(host, q.Id);
        Assert.AreEqual(subject, intake.People.Single().Matches.Single().Id);
        Assert.IsFalse(intake.IsSavable);

        // Linked on the inquiry, with an age: their record gets the birth year it lacks.
        q.HelpRequest.SetSubject(subject, family);
        q.AboutAge = "15";
        q.IntakeForm.Details.Weight = "120 lb";
        q = await q.SaveAsync();
        intake = await (await DecideAsync(host, q.Id)).SaveAsync();
        Assert.IsNotNull((await host.GetDataPortal<PersonEdit>().PortalFetchAsync(subject)).BirthYear);

        // The new case's profile offers the earlier description until someone saves it (CASE-5).
        async Task<MissingPersonProfileEdit> ProfileAsync() => await host.GetDataPortal<MissingPersonProfileEdit>().PortalFetchAsync(intake.CaseId!.Value, subject);
        var profile = await ProfileAsync();
        Assert.IsTrue(profile.FromEarlierCase);
        Assert.AreEqual("5 ft 4 in", profile.Details.Height);
        Assert.AreEqual("120 lb", profile.Details.Weight);
        Assert.IsTrue(string.IsNullOrEmpty(profile.Details.Clothing), "What they wore belongs to one disappearance.");
        profile.Details.Height = null;
        _ = await profile.SaveAsync();
        profile = await ProfileAsync();
        Assert.IsFalse(profile.FromEarlierCase);
        Assert.IsTrue(string.IsNullOrEmpty(profile.Details.Height), "Cleared on purpose stays cleared.");
    }

    [TestMethod]
    public async Task OpenIntakesHaveTheirOwnList()
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var id = (await (await NewIntakeAsync(host, Unique("Listed"))).SaveAsync()).Id;
        async Task<List<Guid>> ListAsync() => [.. (await host.GetDataPortal<InquiryList>().PortalFetchAsync(InquiryListKind.OpenIntakes, Guid.Empty)).Select(i => i.Id)];
        CollectionAssert.Contains(await ListAsync(), id);
        _ = await (await DecideAsync(host, id)).SaveAsync();
        CollectionAssert.DoesNotContain(await ListAsync(), id);
    }

    [TestMethod]
    [DataRow(" Sample ", "Sample", "", "")]
    [DataRow("Sample Person", "Sample", "", "Person")]
    [DataRow("Sample Ann Marie Person", "Sample", "Ann Marie", "Person")]
    [DataRow("Person, Sample", "Sample", "", "Person")]
    [DataRow("Sample Person, Jr.", "Sample", "", "Person Jr.")]
    [DataRow("Sample Lee Person III", "Sample", "Lee", "Person III")]
    [DataRow("Person, Sample Lee, Jr.", "Sample", "Lee", "Person Jr.")]
    public async Task NamesAreSplitAsPeopleGiveThem(string name, string given, string middle, string family)
    {
        var user = await TestData.CreateUserAsync("intake");
        await using var host = HostFor(await SignInAsync(user));
        var q = await host.GetDataPortal<InquiryEdit>().PortalCreateAsync();
        q.AboutName = name;
        q.StartIntake(await TypeAsync(host, InquiryValues.TypeIntake));
        Assert.AreEqual((given, middle, family), (q.IntakeForm.GivenName ?? "", q.IntakeForm.MiddleName ?? "", q.IntakeForm.FamilyName ?? ""));
    }

    private static async Task<bool> FormStoredAsync(Guid inquiryId)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        return await s.Connection.ExecuteScalarAsync<bool>(s.Command(
            "SELECT EXISTS (SELECT 1 FROM mcm.inquiry_intake_form WHERE inquiry_id = @inquiryId)", new { inquiryId }));
    }
}
