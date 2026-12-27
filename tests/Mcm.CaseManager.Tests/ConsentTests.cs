using Csla;
using Csla.Testing;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.Documents;
using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Signed consent forms (PER-9), an adult's signer's legal authority and documents (CASE-20),
/// the notices (CASE-21, CASE-28) and the services that need consent (CASE-27, CASE-28).
/// </summary>
[TestClass]
public sealed class ConsentTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task SetMissingSinceAsync(Guid caseId, DateOnly missingSince)
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.case_file SET missing_since = @missingSince WHERE id = @caseId", new { caseId, missingSince }));
        await s.CommitAsync();
    }

    private static async Task<Dictionary<string, Guid>> ServicesAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var rows = await s.Connection.QueryAsync<(Guid Id, string Name)>(s.Command("SELECT id, name FROM mcm.consent_service", null));
        await s.CommitAsync();
        return rows.ToDictionary(r => r.Name, r => r.Id);
    }

    private static async Task<Guid> SearchAssistanceTypeAsync()
    {
        await using var s = await TestDatabase.SessionsFor(null).BeginAsync();
        var id = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("SELECT id FROM mcm.activity_type WHERE name = 'Search assistance'", null));
        await s.CommitAsync();
        return id;
    }

    private static async Task AddAsync(CslaTestHost host, Guid caseId, Guid personId, string role)
    {
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = personId;
        p.Role = role;
        p = await p.SaveAsync();
    }

    /// <summary>A case with a subject born <paramref name="born"/> and a parent, the editor assigned.</summary>
    private static async Task<(Guid CaseId, Guid Subject, Guid Parent)> CaseWithPeopleAsync(Guid editor, DateTime born)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, editor, "edit", lead: true);
        await SetMissingSinceAsync(caseId, new DateOnly(2026, 3, 1));
        var subject = await TestData.CreatePersonAsync("Sample", Unique("Subject"), birthDate: born);
        var parent = await TestData.CreatePersonAsync("Sample", Unique("Signer"));
        await using var host = HostFor(await SignInAsync(editor));
        await AddAsync(host, caseId, subject, ParticipantRoles.Subject);
        await AddAsync(host, caseId, parent, ParticipantRoles.ParentGuardian);
        return (caseId, subject, parent);
    }

    private static async Task<Guid> RecordSearchAsync(Guid userId, Guid? caseId, Guid? inquiryId, Guid typeId)
    {
        var (id, _) = await new ActivityDal(TestDatabase.SessionsFor(userId)).InsertAsync(new ActivityData(Guid.Empty, inquiryId, caseId, null, typeId,
            DateTimeOffset.UtcNow, 60, null, "Synthetic search of the park.", null, null, null, 0));
        return id;
    }

    [TestMethod]
    public async Task AMinorsFormCountsOnceValidatedAndSearchAssistanceNeedsIt()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, subject, parent) = await CaseWithPeopleAsync(editor, new DateTime(2012, 5, 1));
        var services = await ServicesAsync();
        var search = await SearchAssistanceTypeAsync();

        await using var host = HostFor(await SignInAsync(editor));
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsFalse(c.HasCurrentConsent, "The CASE-28 notice shows.");
        Assert.IsFalse(c.AdultNeedsConsent, "A minor case has no adult notice.");

        // Search assistance can't be recorded without a form (CASE-28), nor on an inquiry.
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await RecordSearchAsync(editor, caseId, null, search));

        var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
        Assert.AreEqual(subject.ToString(), form.SubjectPersonId, "With one subject, the form is for them.");
        Assert.IsFalse(form.IsSavable);
        form.SignedByPersonId = subject.ToString();
        form.Authority = ConsentAuthorities.Parent;
        form.SignedOn = new DateTime(2026, 3, 2);
        form.SetCovers(services["Flyers and posters"], true);
        Assert.IsFalse(form.IsValid, "The person can't sign for themselves.");
        form.SignedByPersonId = parent.ToString();
        Assert.IsTrue(form.IsSavable);
        form = await form.SaveAsync();

        // Signed, but not validated: it doesn't count yet, and can't be checked (CASE-32).
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsFalse(c.HasCurrentConsent);
        StringAssert.Contains(c.Consents.Single().Missing, "validated");
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id));

        // Validated with a selfie, it still waits for the check.
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        form = await form.SaveAsync();
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsFalse(c.HasCurrentConsent);
        StringAssert.Contains(c.Consents.Single().Missing, "a check by someone at MCM");
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);

        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(c.HasCurrentConsent);
        Assert.IsTrue(c.Consents.Single().IsCurrent, "A minor's form counts once validated and checked.");
        StringAssert.Contains(c.ServicesWithoutConsent, "Search assistance", "The notice names what is still not covered.");
        Assert.DoesNotContain("Flyers", c.ServicesWithoutConsent);
        // While the form stands, its person stays a subject and its signer stays on the case.
        foreach (var person in new[] { subject, parent })
        {
            var row = c.Participants.Single(p => p.PersonId == person);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<RemoveCaseParticipantCommand>().PortalExecuteAsync(caseId, row.Id));
        }
        // It doesn't cover search assistance yet.
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await RecordSearchAsync(editor, caseId, null, search));

        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        form.SetCovers(services["Search assistance"], true);
        form = await form.SaveAsync();
        var activityId = await RecordSearchAsync(editor, caseId, null, search);
        Assert.AreNotEqual(Guid.Empty, activityId);

        // Withdrawn: it stops counting at once, and no longer changes.
        await host.GetDataPortal<WithdrawConsentCommand>().PortalExecuteAsync(caseId, form.Id, "Mother called on 3/9 to withdraw it.");
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsFalse(c.HasCurrentConsent);
        Assert.IsTrue(c.Consents.Single().IsWithdrawn);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await RecordSearchAsync(editor, caseId, null, search));
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsFalse(form.CanChange);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<WithdrawConsentCommand>().PortalExecuteAsync(caseId, form.Id, "Again."));
    }

    [TestMethod]
    public async Task AnAdultsFormNeedsLegalAuthorityDocumentsAndACheck()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, subject, parent) = await CaseWithPeopleAsync(editor, new DateTime(1990, 5, 1));
        var services = await ServicesAsync();

        await using var host = HostFor(await SignInAsync(editor));
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(c.AdultNeedsConsent, "The CASE-21 notice shows.");

        var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
        Assert.IsTrue(form.ForAdult);
        form.SignedByPersonId = parent.ToString();
        form.Authority = ConsentAuthorities.Parent;
        form.SignedOn = new DateTime(2026, 3, 2);
        form.SetCovers(services["Alerts"], true);
        Assert.IsFalse(form.IsValid, "A parent has no legal authority for an adult (CASE-20).");
        form.Authority = ConsentAuthorities.Other;
        Assert.IsFalse(form.IsValid, "Other says what the authority is.");
        form.AuthorityNote = "Synthetic tribal court appointment.";
        form.Authority = ConsentAuthorities.Conservatorship;
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        Assert.IsTrue(form.IsSavable);
        form = await form.SaveAsync();

        // Not current until the documents are attached and checked.
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsFalse(c.HasCurrentConsent);
        Assert.IsTrue(c.AdultNeedsConsent);
        Assert.IsNotNull(c.Consents.Single().Missing);
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id));

        var document = await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Consent, form.Id);
        var token = Guid.NewGuid();
        document.AttachFile(token, "conservatorship order.pdf", 3);
        document.Description = "Synthetic court order";
        Uploads.Register(token, editor, new MemoryStream([1, 2, 3]), 3);
        document = await document.SaveAsync();
        var files = await host.GetDataPortal<DocumentList>().PortalFetchAsync(RecordRef.Consent, form.Id);
        Assert.HasCount(1, files);

        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);
        c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(c.HasCurrentConsent);
        Assert.IsFalse(c.AdultNeedsConsent, "The adult notice lifts (CASE-21).");

        // Changing the signer's authority clears the check, which must be made again.
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsNotNull(form.VerifiedAt);
        form.Authority = ConsentAuthorities.CourtOrder;
        form = await form.SaveAsync();
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsNull(form.VerifiedAt);
        Assert.IsFalse(form.IsCurrent);
    }

    [TestMethod]
    public async Task ANotarizedFormKeepsTheNotaryBlockAndANewMethodClearsTheCheck()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, _, parent) = await CaseWithPeopleAsync(editor, new DateTime(2012, 5, 1));
        var services = await ServicesAsync();
        await using var host = HostFor(await SignInAsync(editor));
        var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
        form.SignedByPersonId = parent.ToString();
        form.Authority = ConsentAuthorities.Parent;
        form.SignedOn = new DateTime(2026, 3, 2);
        form.SetCovers(services["Flyers and posters"], true);
        form.MediaRestrictions = "No television.";
        Assert.IsTrue(form.IsValid, "It can be recorded before it is validated.");

        form.ValidationMethod = ConsentValidations.Notary;
        Assert.IsFalse(form.IsValid, "A notarized form gives the date and state.");
        form.NotarizedOn = new DateTime(2026, 3, 1);
        form.NotaryState = "Minnesota";
        Assert.IsFalse(form.IsValid, "Notarized before it was signed.");
        form.NotarizedOn = DateTime.Today.AddDays(30);
        Assert.IsFalse(form.IsValid, "Notarized in the future.");
        form.NotaryName = new string('x', 201);
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        Assert.IsTrue(form.IsValid, "The hidden notary block doesn't block another method.");
        form.ValidationMethod = ConsentValidations.Notary;
        form.NotarizedOn = new DateTime(2026, 3, 3);
        Assert.IsFalse(form.IsValid, "The notary's name is too long.");
        form.NotaryName = null;
        Assert.IsTrue(form.IsValid, "A commission that doesn't expire is left empty.");
        form.NotaryCommissionExpires = new DateTime(2026, 3, 2);
        Assert.IsFalse(form.IsValid, "The commission had expired.");
        form.NotaryCommissionExpires = new DateTime(2030, 1, 31);
        form.NotaryCounty = "Sample County";
        form.NotaryName = "Sample Notary";
        form.NotaryTitle = "Notary Public";
        form = await form.SaveAsync();

        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.AreEqual(new DateTime(2026, 3, 3), form.NotarizedOn);
        Assert.AreEqual(new DateTime(2030, 1, 31), form.NotaryCommissionExpires);
        Assert.AreEqual("Minnesota", form.NotaryState);
        Assert.AreEqual("Sample County", form.NotaryCounty);
        Assert.AreEqual("Sample Notary", form.NotaryName);
        Assert.AreEqual("Notary Public", form.NotaryTitle);
        Assert.IsFalse(form.IsCurrent, "Notarized, but not checked.");
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);

        // The restriction shows where publicity is recorded, and on the case.
        var publicity = await host.GetDataPortal<PublicityEdit>().PortalCreateAsync(caseId);
        Assert.AreEqual("No television.", publicity.MediaRestrictions);
        var c = await host.GetDataPortal<CaseEdit>().PortalFetchAsync(caseId);
        Assert.IsTrue(c.HasCurrentConsent);
        Assert.AreEqual("No television.", c.Consents.Single().MediaRestrictions);

        // The server refuses what the form's rules would (CASE-32).
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsTrue(form.IsCurrent);
        var bad = new ConsentUpdate(form.Id, caseId, Guid.Parse(form.SubjectPersonId!), parent, ConsentAuthorities.Parent, null,
            new DateOnly(2026, 3, 2), null, form.Services, form.Version, ConsentValidations.Notary,
            new ConsentNotary(new DateOnly(2026, 3, 3), "Minnesota", null, null, null, new DateOnly(2026, 3, 1)), null);
        await Assert.ThrowsExactlyAsync<ChangeRefusedException>(async () => await new ConsentDal(TestDatabase.SessionsFor(editor)).UpdateAsync(bad));

        // Changing the notary's details clears the check; other fields don't.
        form.Notes = "Synthetic note.";
        form = await form.SaveAsync();
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsTrue(form.IsCurrent, "A note leaves the check alone.");
        form.NotaryCounty = "Other County";
        form = await form.SaveAsync();
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsNull(form.VerifiedAt);
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);

        // Another way of validating it is checked again; the notary block goes.
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsTrue(form.IsCurrent);
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        form = await form.SaveAsync();
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsNull(form.VerifiedAt);
        Assert.IsFalse(form.IsCurrent);
        Assert.IsNull(form.NotarizedOn);
        Assert.IsTrue(string.IsNullOrEmpty(form.NotaryState));
    }

    [TestMethod]
    public async Task ACheckMadeForAMinorIsMadeAgainOnceTheyCountAsAnAdult()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var (caseId, subject, signer) = await CaseWithPeopleAsync(editor, new DateTime(2012, 5, 1));
        var services = await ServicesAsync();
        await using var host = HostFor(await SignInAsync(editor));
        var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
        form.SignedByPersonId = signer.ToString();
        form.Authority = ConsentAuthorities.Guardianship;
        form.SignedOn = new DateTime(2026, 3, 2);
        form.ValidationMethod = ConsentValidations.SelfieWithId;
        form.SetCovers(services["Alerts"], true);
        form = await form.SaveAsync();
        await host.GetDataPortal<VerifyConsentCommand>().PortalExecuteAsync(caseId, form.Id);

        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.person SET birth_date = DATE '1990-05-01' WHERE id = @subject", new { subject }));
            await s.CommitAsync();
        }
        form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(form.Id);
        Assert.IsFalse(form.IsCurrent);
        Assert.IsNull(form.VerifiedAt, "The page offers the check again.");
        StringAssert.Contains(form.Missing, "a check by someone at MCM");
    }

    [TestMethod]
    public async Task OnlyThoseWhoMayChangeTheCaseRecordForms()
    {
        var editor = await TestData.CreateUserAsync("case_worker");
        var reader = await TestData.CreateUserAsync("case_worker");
        var (caseId, _, parent) = await CaseWithPeopleAsync(editor, new DateTime(2012, 5, 1));
        await TestData.AssignAsync(caseId, reader, "read");
        var services = await ServicesAsync();
        Guid formId;
        await using (var host = HostFor(await SignInAsync(editor)))
        {
            var form = await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId);
            form.SignedByPersonId = parent.ToString();
            form.Authority = ConsentAuthorities.Parent;
            form.SignedOn = new DateTime(2026, 3, 2);
            form.SetCovers(services["Social media"], true);
            form = await form.SaveAsync();
            formId = form.Id;
        }
        await using (var host = HostFor(await SignInAsync(reader)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<ConsentEdit>().PortalCreateAsync(caseId));
            var form = await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(formId);
            Assert.IsFalse(form.CanChange);
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<WithdrawConsentCommand>().PortalExecuteAsync(caseId, formId, "Not mine to withdraw."));
        }
        var outsider = await TestData.CreateUserAsync("case_worker");
        await using (var host = HostFor(await SignInAsync(outsider)))
        {
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () => await host.GetDataPortal<ConsentEdit>().PortalFetchAsync(formId));
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<DocumentEdit>().PortalCreateAsync(RecordRef.Consent, formId));
        }
    }
}
