using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The professional contact report (PRO-3).</summary>
[TestClass]
public sealed class ProfessionalReportTests
{
    private sealed record Line(string Kind, Guid? Id, string Name, int Members, int Contacts, int Cases, string? CaseNumbers);

    private static async Task<Line[]> RunAsync(Guid user, Guid? typeId = null, string? kind = null, Guid? orgId = null)
    {
        await using var host = HostFor(await SignInAsync(user));
        var today = McmTime.LocalDate(DateTimeOffset.UtcNow);
        var report = await host.GetDataPortal<ProfessionalContactReport>().PortalFetchAsync(
            today.AddYears(-1).ToDateTime(TimeOnly.MinValue), today.AddDays(1).ToDateTime(TimeOnly.MinValue), typeId, kind, orgId);
        return [.. report.Lines.Select(l => new Line(l.Kind, l.Id, l.Name, l.Members, l.Contacts, l.Cases, l.CaseNumbers))];
    }

    [TestMethod]
    public async Task DirectorsSeeContactsByProfessionalAndOrganization()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var detective = await TestData.CreatePersonAsync("Sloane", "Badge" + Guid.NewGuid().ToString("N")[..6]);
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);

        Guid org, otherOrg, typeId;
        string number;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            org = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.organization (name, kind) VALUES (@name, 'law_enforcement') RETURNING id",
                new { name = "Synthetic PD " + Guid.NewGuid().ToString("N")[..8] }));
            otherOrg = await s.Connection.ExecuteScalarAsync<Guid>(s.Command(
                "INSERT INTO mcm.organization (name, kind) VALUES (@name, 'school') RETURNING id",
                new { name = "Synthetic School " + Guid.NewGuid().ToString("N")[..8] }));
            typeId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("SELECT id FROM mcm.professional_type WHERE name = 'Detective'"));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.person_organization (person_id, organization_id, professional_type_id) VALUES (@detective, @org, @typeId)",
                new { detective, org, typeId }));
            number = await s.Connection.ExecuteScalarAsync<string>(s.Command("SELECT number FROM mcm.case_file WHERE id = @caseId", new { caseId })) ?? "";
            await s.CommitAsync();
        }
        // On the case, and the contact for a referral on it.
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
            p.PersonId = detective;
            p.Role = ParticipantRoles.Other;
            _ = await p.SaveAsync();
        }
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.referral (case_id, organization_id, contact_person_id, referred_on, recorded_by)
                VALUES (@caseId, @org, @detective, mcm.local_today(), @lead)
                """, new { caseId, org, detective, lead }));
            await s.CommitAsync();
        }

        var lines = await RunAsync(director);
        var pro = lines.Single(l => l.Kind == ProfessionalReportRowKinds.Professional && l.Id == detective);
        Assert.AreEqual((2, 1, number), (pro.Contacts, pro.Cases, pro.CaseNumbers), "The case and the referral, on one case.");
        var o = lines.Single(l => l.Kind == ProfessionalReportRowKinds.Organization && l.Id == org);
        Assert.AreEqual((2, 1), (o.Contacts, o.Cases), "The referral to it, and its detective's case.");
        Assert.IsTrue(lines.Single(l => l.Kind == ProfessionalReportRowKinds.ProfessionalType && l.Name == "Detective").Members >= 1);
        Assert.IsTrue(lines.Any(l => l.Kind == ProfessionalReportRowKinds.OrganizationKind && l.Name == "law_enforcement"));

        // Filters.
        Assert.IsFalse((await RunAsync(director, orgId: otherOrg)).Any(l => l.Id == detective || l.Id == org));
        // An attorney at the same organization, on another case: counted for the organization, but
        // not when only detectives are asked for.
        var attorney = await TestData.CreatePersonAsync("Reese", "Counsel" + Guid.NewGuid().ToString("N")[..6]);
        var otherCase = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(otherCase, lead, "edit", lead: true);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("""
                INSERT INTO mcm.person_organization (person_id, organization_id, professional_type_id)
                VALUES (@attorney, @org, (SELECT id FROM mcm.professional_type WHERE name = 'Attorney'))
                """, new { attorney, org }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(otherCase);
            p.PersonId = attorney;
            p.Role = ParticipantRoles.Other;
            _ = await p.SaveAsync();
        }
        Assert.AreEqual(3, (await RunAsync(director)).Single(l => l.Kind == ProfessionalReportRowKinds.Organization && l.Id == org).Contacts);
        var detectivesOnly = await RunAsync(director, typeId: typeId);
        Assert.AreEqual(2, detectivesOnly.Single(l => l.Kind == ProfessionalReportRowKinds.Organization && l.Id == org).Contacts);
        Assert.IsFalse(detectivesOnly.Any(l => l.Kind == ProfessionalReportRowKinds.ProfessionalType && l.Name == "Attorney"));
        Assert.IsTrue((await RunAsync(director, typeId: typeId, kind: "law_enforcement")).Any(l => l.Id == detective));

        // It names people and case numbers: logged, and for Directors only.
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            const string Logged = """
                SELECT count(*) FROM audit.access_log
                 WHERE user_id = @director AND action = 'report' AND detail LIKE 'professional contact report%'
                   AND record_type = @type AND @id = ANY(record_ids)
                """;
            Assert.IsTrue(await conn.ExecuteScalarAsync<int>(Logged, new { director, type = "person", id = detective }) >= 1);
            Assert.IsTrue(await conn.ExecuteScalarAsync<int>(Logged, new { director, type = "organization", id = org }) >= 1);
            Assert.IsTrue(await conn.ExecuteScalarAsync<int>(Logged, new { director, type = "case", id = caseId }) >= 1);
        }
        await using (var host = HostFor(await SignInAsync(lead)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<ProfessionalContactReport>().PortalFetchAsync(DateTime.Today, DateTime.Today, (Guid?)null, (string?)null, (Guid?)null));

        // A Director who takes part in the case doesn't see it counted (TEAM-11).
        var involved = await TestData.CreateUserAsync("director");
        var own = await TestData.CreatePersonAsync("Ira", "Own" + Guid.NewGuid().ToString("N")[..6]);
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @own WHERE id = @involved", new { own, involved }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseId, @own, 'reporting_party')", new { caseId, own }));
            await s.CommitAsync();
        }
        var forInvolved = await RunAsync(involved);
        Assert.IsFalse(forInvolved.Any(l => l.Id == detective), "The detective's only contacts are on that case.");
        Assert.AreEqual(1, forInvolved.Single(l => l.Kind == ProfessionalReportRowKinds.Organization && l.Id == org).Contacts, "Only the attorney's case.");
    }
}
