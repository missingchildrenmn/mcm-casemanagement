using Csla;
using Dapper;
using Mcm.CaseManager.Business.Cases;
using Mcm.CaseManager.Business.People;
using Mcm.CaseManager.Dal;
using static Mcm.CaseManager.Tests.PeopleTests;

namespace Mcm.CaseManager.Tests;

/// <summary>The Directors' consolidated file of a PEP (PEP-11) and highlights (PEP-13).</summary>
[TestClass]
public sealed class PepConsolidatedTests
{
    private static string Unique(string stem) => stem + Guid.NewGuid().ToString("N")[..8];

    private static async Task<Guid> ParticipateAsync(Guid lead, Guid person)
    {
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using var host = HostFor(await SignInAsync(lead));
        var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
        p.PersonId = person;
        p.Role = ParticipantRoles.Other;
        p = await p.SaveAsync();
        var f = await host.GetDataPortal<FindingEdit>().PortalCreateAsync(caseId, p.Id);
        f.Source = "Synthetic county court records";
        f.RecordType = "protection_order";
        f.Description = "Synthetic: an expired order.";
        f.MatchedName = true;
        f.MatchConfidence = "possible";
        _ = await f.SaveAsync();
        return caseId;
    }

    private static async Task<(Guid Director, Guid Lead, Guid Pep)> DesignatedAsync()
    {
        var director = await TestData.CreateUserAsync("director");
        var lead = await TestData.CreateUserAsync("case_worker");
        var pep = await TestData.CreatePersonAsync("Rowan", Unique("Consfam"));
        _ = await ParticipateAsync(lead, pep);
        await using (var host = HostFor(await SignInAsync(director)))
            _ = await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(pep, true, "Synthetic: a pattern");
        return (director, lead, pep);
    }

    [TestMethod]
    public async Task DirectorsSeeEverythingDrawnFromCasesAndMergedRecords()
    {
        var (director, lead, pep) = await DesignatedAsync();
        // A duplicate record with its own case, alias and contact detail, merged into the PEP.
        var duplicate = await TestData.CreatePersonAsync("Rowan", Unique("Dup"));
        _ = await ParticipateAsync(lead, duplicate);
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
        {
            await conn.ExecuteAsync("INSERT INTO mcm.person_alias (person_id, name) VALUES (@duplicate, 'Synthetic Alias')", new { duplicate });
            await conn.ExecuteAsync("INSERT INTO mcm.contact_method (person_id, kind, value, safety) VALUES (@duplicate, 'phone', '555-0100', 'unsafe')",
                new { duplicate });
        }

        await using (var host = HostFor(await SignInAsync(director)))
        {
            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(pep, duplicate, "Synthetic: same person", (Guid?)null);
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
            Assert.AreEqual(2, file.Items.Count(i => i.Kind == PepItemKinds.Participation));
            var findings = file.Items.Where(i => i.Kind == PepItemKinds.Finding).ToList();
            Assert.AreEqual(2, findings.Count);
            Assert.IsTrue(findings.All(f => f.Unconfirmed), "BGC-2: a possible match says so.");
            Assert.IsTrue(file.Identity.Any(x => x.Section == "name" && x.Value == "Synthetic Alias"));
            Assert.IsTrue(file.Identity.Any(x => x.Section == "contact" && x.Value == "555-0100" && x.Note!.Contains("unsafe", StringComparison.Ordinal)));
        }

        // PEP-14: material drawn from cases is for the Directors only.
        await using (var host = HostFor(await SignInAsync(lead)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep));
    }

    [TestMethod]
    public async Task AHighlightFollowsAPartAMergeFolds()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var duplicate = await TestData.CreatePersonAsync("Rowan", Unique("Dup"));
        // Both have the same part in one case.
        var caseId = await TestData.CreateCaseAsync();
        await TestData.AssignAsync(caseId, lead, "edit", lead: true);
        await using (var host = HostFor(await SignInAsync(lead)))
        {
            foreach (var who in new[] { pep, duplicate })
            {
                var p = await host.GetDataPortal<CaseParticipantEdit>().PortalCreateAsync(caseId);
                p.PersonId = who;
                p.Role = ParticipantRoles.Other;
                _ = await p.SaveAsync();
            }
        }
        await using (var host = HostFor(await SignInAsync(director)))
        {
            // Designated too, so the Director can mark the duplicate's part on its own file.
            _ = await host.GetDataPortal<PepDesignationCommand>().PortalExecuteAsync(duplicate, true, "Synthetic: a pattern");
            var dupFile = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(duplicate);
            var part = dupFile.Items.Single(i => i.Kind == PepItemKinds.Participation && i.CaseId == caseId);
            _ = await host.GetDataPortal<PepHighlightCommand>().PortalExecuteAsync(duplicate, PepItemKinds.Participation, part.Id, (string?)"Synthetic: drove the family");

            _ = await host.GetDataPortal<MergePeopleCommand>().PortalExecuteAsync(pep, duplicate, "Synthetic: same person", (Guid?)null);
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
            var kept = file.Items.Single(i => i.Kind == PepItemKinds.Participation && i.CaseId == caseId);
            Assert.AreEqual("Synthetic: drove the family", kept.HighlightComment);
            Assert.AreEqual(0, file.LostHighlights.Count);
        }
    }

    [TestMethod]
    public async Task DirectorsMarkHighlightsOnItemsOfTheFile()
    {
        var (director, lead, pep) = await DesignatedAsync();
        var other = await TestData.CreatePersonAsync("Ellis", Unique("Other"));
        _ = await ParticipateAsync(lead, other);
        await using var host = HostFor(await SignInAsync(director));
        var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
        var finding = file.Items.Single(i => i.Kind == PepItemKinds.Finding);
        var cmd = host.GetDataPortal<PepHighlightCommand>();

        var marked = await cmd.PortalExecuteAsync(pep, PepItemKinds.Finding, finding.Id, (string?)"Synthetic: same county as the others");
        // Marked again: the comment changes, the highlight stays one.
        var again = await cmd.PortalExecuteAsync(pep, PepItemKinds.Finding, finding.Id, (string?)"Synthetic: same county");
        Assert.AreEqual(marked.HighlightId, again.HighlightId);
        file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
        var item = file.Items.Single(i => i.Kind == PepItemKinds.Finding);
        Assert.AreEqual("Synthetic: same county", item.HighlightComment);

        // Only items on this person's file: another person's finding is refused.
        Guid othersFinding;
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            othersFinding = await conn.ExecuteScalarAsync<Guid>("""
                SELECT f.id FROM mcm.background_finding f JOIN mcm.case_participant cp ON cp.id = f.case_participant_id WHERE cp.person_id = @other
                """, new { other });
        await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
            await cmd.PortalExecuteAsync(pep, PepItemKinds.Finding, othersFinding, (string?)null));

        _ = await cmd.PortalExecuteAsync(pep, marked.HighlightId!.Value);
        file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
        Assert.IsFalse(file.Items.Any(i => i.IsHighlight));

        // A highlight whose item leaves the file is listed apart, so it can be removed.
        _ = await cmd.PortalExecuteAsync(pep, PepItemKinds.Finding, finding.Id, (string?)"Synthetic: kept apart");
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            await conn.ExecuteAsync("UPDATE mcm.pep_highlight SET item_id = @other WHERE person_id = @pep", new { other = Guid.NewGuid(), pep });
        file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
        Assert.AreEqual("Synthetic: kept apart", file.LostHighlights.Single().Comment);
        _ = await cmd.PortalExecuteAsync(pep, file.LostHighlights[0].HighlightId);

        await using (var workerHost = HostFor(await SignInAsync(lead)))
            await Assert.ThrowsExactlyAsync<Csla.Security.SecurityException>(async () =>
                await workerHost.GetDataPortal<PepHighlightCommand>().PortalExecuteAsync(pep, PepItemKinds.Finding, finding.Id, (string?)null));
    }
}
