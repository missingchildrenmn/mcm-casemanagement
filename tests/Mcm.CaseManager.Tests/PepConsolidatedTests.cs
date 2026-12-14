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
    public async Task PrintingTheFileNeedsExportAndIsLoggedWithItsSections()
    {
        var (director, _, pep) = await DesignatedAsync();
        // PEP-15, ADM-3: a Director without the Export permission can't print.
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var ex = await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep, "summary,background_finding"));
            Assert.IsInstanceOfType<Csla.Security.SecurityException>(ex.BusinessException);
        }

        var exporter = await TestData.CreateUserAsync("director", "export");
        await using (var host = HostFor(await SignInAsync(exporter)))
        {
            var refused = await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep, "nonsense"));
            Assert.IsInstanceOfType<ChangeRefusedException>(refused.BusinessException, "No known section: nothing to print.");
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep, "background_finding, summary,unknown");
            Assert.AreEqual(1, file.Items.Count(i => i.Kind == PepItemKinds.Finding));
        }

        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        Assert.AreEqual(1, await conn.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM audit.access_log WHERE user_id = @director AND action = 'access-denied' AND detail = 'pep consolidated print'",
            new { director }), "A refused print is recorded.");
        var logged = (await conn.QueryAsync<(string Detail, Guid[] Ids)>(
            "SELECT detail, record_ids FROM audit.access_log WHERE user_id = @exporter AND action = 'export' AND record_type = 'pep_file'",
            new { exporter })).ToList();
        Assert.AreEqual(1, logged.Count, "AUD-2: the print is an export.");
        Assert.AreEqual("consolidated print: summary,background_finding", logged[0].Detail, "The sections, in printing order.");
        var findingId = await conn.ExecuteScalarAsync<Guid>("SELECT f.id FROM mcm.background_finding f JOIN mcm.case_participant p ON p.id = f.case_participant_id WHERE p.person_id = @pep", new { pep });
        var participationId = await conn.ExecuteScalarAsync<Guid>("SELECT id FROM mcm.case_participant WHERE person_id = @pep", new { pep });
        CollectionAssert.Contains(logged[0].Ids, pep);
        CollectionAssert.Contains(logged[0].Ids, findingId);
        CollectionAssert.DoesNotContain(logged[0].Ids, participationId, "Only what the chosen sections print.");

        // Records, notes and highlights: what the printout shows is what the entry names.
        Guid recordId, noteId;
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            recordId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.pep_record (person_id, kind, description, matched_on, match_confidence, source, recorded_by)
                VALUES (@pep, 'other', 'Synthetic: an outside record.', ARRAY['name'], 'likely', 'other', @exporter) RETURNING id
                """, new { pep, exporter }));
            noteId = await s.Connection.ExecuteScalarAsync<Guid>(s.Command("""
                INSERT INTO mcm.pep_note (person_id, title, body, written_by) VALUES (@pep, 'Synthetic note', 'Synthetic body', @exporter) RETURNING id
                """, new { pep, exporter }));
            await s.CommitAsync();
        }
        await using (var host = HostFor(await SignInAsync(exporter)))
        {
            _ = await host.GetDataPortal<PepHighlightCommand>().PortalExecuteAsync(pep, PepItemKinds.Participation, participationId, (string?)null);
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep, "notes,records,highlights");
            Assert.AreEqual(recordId, file.PrintRecords!.Single().Id);
            Assert.AreEqual(noteId, file.PrintNotes!.Single().Id);
            Assert.IsTrue(string.IsNullOrEmpty(file.PrintSummary), "Not chosen.");
        }
        var second = await conn.QueryFirstAsync<(string Detail, Guid[] Ids)>(
            "SELECT detail, record_ids FROM audit.access_log WHERE user_id = @exporter AND action = 'export' AND record_type = 'pep_file' ORDER BY at DESC",
            new { exporter });
        Assert.AreEqual("consolidated print: highlights,records,notes", second.Detail);
        CollectionAssert.IsSubsetOf(new[] { pep, participationId, recordId, noteId }, second.Ids);
        CollectionAssert.DoesNotContain(second.Ids, findingId, "A finding that isn't highlighted isn't printed.");
    }

    [TestMethod]
    public async Task AHighlightOnAnItemADirectorCantSeeIsHiddenFromThem()
    {
        var (director, _, pep) = await DesignatedAsync();
        var caseId = (await ScalarCaseAsync(pep));
        await using (var host = HostFor(await SignInAsync(director)))
        {
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
            var part = file.Items.Single(i => i.Kind == PepItemKinds.Participation);
            _ = await host.GetDataPortal<PepHighlightCommand>().PortalExecuteAsync(pep, PepItemKinds.Participation, part.Id, (string?)"Synthetic: drove the family");
        }
        // Another Director who takes part in that case can't see it (TEAM-11), nor its highlight.
        var other = await TestData.CreateUserAsync("director");
        var own = await TestData.CreatePersonAsync("Quinn", Unique("Own"));
        await using (var s = await TestDatabase.SessionsFor(null).BeginAsync())
        {
            await s.Connection.ExecuteAsync(s.Command("UPDATE mcm.app_user SET person_id = @own WHERE id = @other", new { own, other }));
            await s.Connection.ExecuteAsync(s.Command(
                "INSERT INTO mcm.case_participant (case_id, person_id, role) VALUES (@caseId, @own, 'reporting_party')", new { caseId, own }));
            await s.CommitAsync();
        }
        Guid highlightId;
        await using (var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString))
            highlightId = await conn.ExecuteScalarAsync<Guid>("SELECT id FROM mcm.pep_highlight WHERE person_id = @pep", new { pep });
        await using (var host = HostFor(await SignInAsync(other)))
        {
            var file = await host.GetDataPortal<PepConsolidatedFile>().PortalFetchAsync(pep);
            Assert.IsFalse(file.Items.Any(i => i.CaseId == caseId));
            Assert.AreEqual(0, file.LostHighlights.Count, "Hidden, not 'gone from the file'.");
            await Assert.ThrowsExactlyAsync<DataPortalException>(async () =>
                await host.GetDataPortal<PepHighlightCommand>().PortalExecuteAsync(pep, highlightId));
        }
    }

    private static async Task<Guid> ScalarCaseAsync(Guid person)
    {
        await using var conn = await TestDatabase.OpenAsync(TestDatabase.AppConnectionString);
        return await conn.ExecuteScalarAsync<Guid>("SELECT case_id FROM mcm.case_participant WHERE person_id = @person LIMIT 1", new { person });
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
